using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record SusStation(double Station, double X, double Y, double ExistingGround);

public sealed record SusRequest(
    string ChainOccurrence, TinDataset Surface, string Crs, string Datum, IReadOnlyList<SusStation> Stations,
    string SamplePolicy, string ExpectedRevision, string ActualRevision);

public sealed record SusSample(
    double Station, double? Elevation, int TriangleIndex, string Source, string Datum, string Status,
    double? ErrorEstimate = null);

public sealed record SusGroundDelta(double Station, double OldGround, double NewGround, double Delta);

public sealed record SusResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<SusSample> Samples, IReadOnlyList<SusGroundDelta> GroundDeltas,
    int ValidCount, int HoleCount, int OutsideCount, int ZeroValidCount, int FailedKeepExistingCount,
    bool RawStationUnchanged, string ResultRevision,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt,
        bool FailureKeepsExisting = true,
        bool ErrorEstimateRecorded = false);

public static class StationUpdateSurfaceEngine
{
        public static readonly IReadOnlyList<string> SamplePolicies = new[]
    {
        "VALID_DOMAIN",
        "INCLUDE_HOLES",
        "STRICT",
    };

        private static bool TryInterpolate(TinDataset tin, double px, double py,
        out int triIdx, out double z, out double gradMag)
    {
        triIdx = -1; z = 0; gradMag = 0;
        var verts = tin.Vertices;
        for (int ti = 0; ti < tin.Triangles.Count; ti++)
        {
            var t = tin.Triangles[ti];
            var a = verts[t.A]; var b = verts[t.B]; var c = verts[t.C];
            double v0x = c.X - a.X, v0y = c.Y - a.Y, v1x = b.X - a.X, v1y = b.Y - a.Y, v2x = px - a.X, v2y = py - a.Y;
            double d00 = v0x * v0x + v0y * v0y, d01 = v0x * v1x + v0y * v1y, d02 = v0x * v2x + v0y * v2y;
            double d11 = v1x * v1x + v1y * v1y, d12 = v1x * v2x + v1y * v2y;
            double den = d00 * d11 - d01 * d01;
            if (Math.Abs(den) < 1e-12) continue;
            double u = (d11 * d02 - d01 * d12) / den, v = (d00 * d12 - d01 * d02) / den;
            if (u >= -1e-9 && v >= -1e-9 && u + v <= 1 + 1e-9)
            {
                triIdx = ti;
                z = a.Z + u * (c.Z - a.Z) + v * (b.Z - a.Z);
                double det = v0x * v1y - v1x * v0y;
                if (Math.Abs(det) < 1e-12) gradMag = 0;
                else
                {
                    double dzdx = ((c.Z - a.Z) * v1y - (b.Z - a.Z) * v0y) / det;
                    double dzdy = ((b.Z - a.Z) * v0x - (c.Z - a.Z) * v1x) / det;
                    gradMag = Math.Sqrt(dzdx * dzdx + dzdy * dzdy);
                }
                return true;
            }
        }
        return false;
    }

        private static void Barycentric(TinDataset tin, int triIdx, double px, double py,
        out double u, out double v)
    {
        var t = tin.Triangles[triIdx];
        var a = tin.Vertices[t.A]; var b = tin.Vertices[t.B]; var c = tin.Vertices[t.C];
        double v0x = c.X - a.X, v0y = c.Y - a.Y, v1x = b.X - a.X, v1y = b.Y - a.Y, v2x = px - a.X, v2y = py - a.Y;
        double d00 = v0x * v0x + v0y * v0y, d01 = v0x * v1x + v0y * v1y, d02 = v0x * v2x + v0y * v2y;
        double d11 = v1x * v1x + v1y * v1y, d12 = v1x * v2x + v1y * v2y;
        double den = d00 * d11 - d01 * d01;
        u = (d11 * d02 - d01 * d12) / den;
        v = (d00 * d12 - d01 * d02) / den;
    }

        public static bool LooksLikeCrs(string crs)
    {
        if (string.IsNullOrWhiteSpace(crs)) return false;
        string s = crs.Trim();
        if (s.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase))
        {
            var code = s.Substring(5).Trim();
            if (code.Length == 0 || !code.All(char.IsDigit)) return false;
            return int.TryParse(code, out int n) && n > 0;
        }
        foreach (char ch in s)
        {
            if (char.IsLetterOrDigit(ch) || ch == ' ' || ch == '_' || ch == '-' || ch == '.' || ch == ':') continue;
            return false;
        }
        return s.Length >= 3;
    }

    public static SusResult Run(SusRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var samples = new List<SusSample>();
        var deltas = new List<SusGroundDelta>();
        int valid = 0, hole = 0, outside = 0, zeroValid = 0, failedKeep = 0;

        if (string.IsNullOrWhiteSpace(req.Crs) || string.IsNullOrWhiteSpace(req.Datum)) errors.Add("CRS_DATUM_REQUIRED: Surface CRS/datum 명시.");
        else if (!LooksLikeCrs(req.Crs)) errors.Add($"CRS_UNRESOLVED: '{req.Crs}' 는 CRS 형식이 아닙니다(EPSG:숫자 또는 이름형).");
        if (req.Surface == null || req.Surface.Vertices.Count == 0 || req.Surface.Triangles.Count == 0) errors.Add("SURFACE_REQUIRED: Surface dataset 없음 — 지반고 갱신 불가(NoData 보존).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — Surface revision 재대조.");
        if (req.Stations == null || req.Stations.Count == 0) errors.Add("STATIONS_REQUIRED: 측점 없음 — 갱신 불가.");
        if (string.IsNullOrWhiteSpace(req.SamplePolicy))
            errors.Add("SAMPLE_POLICY_REQUIRED: 샘플 정책 명시 필수(기본값 없음) — " + string.Join("/", SamplePolicies) + ".");
        else if (!SamplePolicies.Contains(req.SamplePolicy, StringComparer.Ordinal))
            errors.Add($"SAMPLE_POLICY_UNKNOWN: '{req.SamplePolicy}' 미지원 — " + string.Join("/", SamplePolicies) + ".");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(유효 Surface 표본에 한한 지반고 delta·NoData 보존·실패 기존값 유지·raw station 불변).");
            return new SusResult(steps, errors, samples, deltas, 0, 0, 0, 0, 0, true, req.ActualRevision, diag, "", "result=REFUSED no_change=TRUE");
        }

        var tin = req.Surface!;
        double minX = tin.Vertices.Min(v => v.X), maxX = tin.Vertices.Max(v => v.X);
        double minY = tin.Vertices.Min(v => v.Y), maxY = tin.Vertices.Max(v => v.Y);
        bool strict = req.SamplePolicy == "STRICT";

        foreach (var st in req.Stations!)
        {
            bool inBbox = st.X >= minX && st.X <= maxX && st.Y >= minY && st.Y <= maxY;
            if (!inBbox)
            {
                outside++;
                samples.Add(new SusSample(st.Station, null, -1, tin.Revision, req.Datum, "OUTSIDE"));
                failedKeep++;
                continue;
            }
            bool hit = TryInterpolate(tin, st.X, st.Y, out int triIdx, out double z, out double gradMag);
            if (hit && strict)
            {
                Barycentric(tin, triIdx, st.X, st.Y, out double u, out double v);
                if (u < 1e-9 || v < 1e-9 || u + v > 1 - 1e-9) hit = false;
            }
            if (hit)
            {
                valid++;
                if (Math.Abs(z) < 1e-9) zeroValid++;
                double? err = (!double.IsNaN(gradMag) && !double.IsInfinity(gradMag)) ? gradMag * 0.001 : (double?)null;
                samples.Add(new SusSample(st.Station, z, triIdx, tin.Revision, req.Datum, "VALID", err));
                deltas.Add(new SusGroundDelta(st.Station, st.ExistingGround, z, z - st.ExistingGround));
            }
            else
            {
                hole++;
                samples.Add(new SusSample(st.Station, null, -1, tin.Revision, req.Datum, "HOLE_NODATA"));
                failedKeep++;
            }
        }

        if (outside > 0) errors.Add($"OUTSIDE_SURFACE: 측점 {outside}건이 Surface 경계 밖 — 기존값 유지.");
        if (hole > 0) errors.Add($"NODATA: 측점 {hole}건이 삼각형 커버리지 없음(홀/NoData) — 기존값 유지.");

        bool errRecorded = samples.Any(s => s.ErrorEstimate.HasValue);
        steps.Add($"측점업데이트 Surface(EDIT) · Chain {req.ChainOccurrence} · Surface {tin.Id}/{tin.Revision} · CRS {req.Crs} · datum {req.Datum} · 정책 {req.SamplePolicy} · 측점 {req.Stations.Count}건.");
        steps.Add($"유효 {valid}건(삼각형 내부 보간·zero 유효 {zeroValid}건) · 홀 {hole}건 · 외부 {outside}건(구분) · triangle/source/datum/오차 기록.");
        steps.Add($"실패 기존값 유지 {failedKeep}건 · raw station 변경 금지 · 유효 Surface 표본에 한한 지반고 delta {deltas.Count}건 · NoData 보존.");
        steps.Add("source revision·typed result·resource receipt로 변경 범위 대조.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-062 측점업데이트(Surface) PROVENANCE]");
        sb.AppendLine("station_xy_surface_revision_aligned=TRUE");
        sb.AppendLine("valid_domain_hole_outside_separated=TRUE");
        sb.AppendLine("triangle_internal_interpolation_TIN001=TRUE");
        sb.AppendLine("triangle_source_datum_error_recorded=" + (errRecorded ? "TRUE" : "FALSE"));
        sb.AppendLine("zero_is_valid=TRUE");
        sb.AppendLine("failure_keeps_existing=TRUE");
        sb.AppendLine("raw_station_unchanged=TRUE");
        sb.AppendLine("ground_delta_valid_surface_samples_only=TRUE");
        sb.AppendLine("nodata_preserved=TRUE");
        sb.AppendLine("sample_policy=" + req.SamplePolicy);
        sb.AppendLine("reuse=TECH-PROFILE-001|TECH-PROFILE-003|TECH-TIN-001");
        var receipt = "[G-062 측점업데이트(Surface) RECEIPT]\nsample_count=" + samples.Count + "\nvalid_count=" + valid + "\nhole_count=" + hole + "\noutside_count=" + outside + "\nzero_valid_count=" + zeroValid + "\nfailed_keep_existing=" + failedKeep + "\nground_deltas=" + deltas.Count + "\nsample_policy=" + req.SamplePolicy + "\nerror_estimates=" + samples.Count(s => s.ErrorEstimate.HasValue) + "\nraw_station_unchanged=TRUE\nnodata_preserved=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_EDIT";
        return new SusResult(steps, errors, samples, deltas, valid, hole, outside, zeroValid, failedKeep, true,
            req.ActualRevision, diag, sb.ToString(), receipt,
            FailureKeepsExisting: true, ErrorEstimateRecorded: errRecorded);
    }
}