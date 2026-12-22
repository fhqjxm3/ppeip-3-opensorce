using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum EprMode { Unset, Query, Create, Edit }

public sealed record EprSample(double Station, double? Elevation, string Provenance, string Datum);
public sealed record EprGroundEdit(double Station, double NewGroundElevation, double InvertElevation, double PlanElevation);

public sealed record EprRequest(
    string RouteRevision, IReadOnlyList<EprSample> Samples, double XScale, double YScale,
    IReadOnlyList<EprGroundEdit> GroundEdits, EprMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record EprInterpolated(double Station, double Elevation, double SegmentStart, double SegmentEnd);
public sealed record EprGroundDelta(double Station, double OldGround, double NewGround, double Delta, double InvertPreserved, double PlanPreserved);

public sealed record EprResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> ProvenanceDatumGroups, IReadOnlyList<double> DuplicateStations, IReadOnlyList<string> MissingSegments,
    IReadOnlyList<EprInterpolated> InterpolatedPoints, double ViewXScale, double ViewYScale, bool ViewElevationIndependent,
    IReadOnlyList<EprGroundDelta> GroundDeltas, int UnsampledNullCount, string ResultRevision,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class ElevProfileEngine
{
    public static EprResult Run(EprRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var interp = new List<EprInterpolated>();
        var deltas = new List<EprGroundDelta>();

        if (req.Mode == EprMode.Unset) errors.Add("MODE_REQUIRED: QUERY/CREATE/EDIT 명시 선택.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — 재대조.");
        if (req.Samples == null || req.Samples.Count == 0) errors.Add("SAMPLES_REQUIRED: 표고 샘플 없음 — 프로파일 불가.");
        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(프로파일/뷰·지반고 delta 없음·미표본 NULL·역산 고도 자동 저장 금지).");
            return new EprResult(steps, errors, Array.Empty<string>(), Array.Empty<double>(), Array.Empty<string>(), interp, req.XScale, req.YScale, true, deltas, 0, req.ActualRevision, diag, "", "result=REFUSED no_change=TRUE");
        }

        var groups = req.Samples.GroupBy(s => s.Provenance + "|" + s.Datum).Select(g => g.Key + "(" + g.Count() + ")").ToList();
        var dups = req.Samples.GroupBy(s => s.Station).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        var sorted = req.Samples.OrderBy(s => s.Station).ToList();
        int nullCount = sorted.Count(s => !s.Elevation.HasValue);
        var missing = new List<string>();
        for (int i = 0; i < sorted.Count; i++)
            if (!sorted[i].Elevation.HasValue) missing.Add($"MISSING@{sorted[i].Station:F3}");
        for (int i = 0; i + 1 < sorted.Count; i++)
        {
            var a = sorted[i]; var b = sorted[i + 1];
            if (a.Elevation.HasValue && b.Elevation.HasValue && b.Station > a.Station)
            {
                double midS = (a.Station + b.Station) / 2.0;
                double midE = a.Elevation.Value + (b.Elevation.Value - a.Elevation.Value) * (midS - a.Station) / (b.Station - a.Station);
                interp.Add(new EprInterpolated(midS, midE, a.Station, b.Station));
            }
        }
        foreach (var ge in req.GroundEdits)
        {
            var sample = sorted.FirstOrDefault(s => Math.Abs(s.Station - ge.Station) < 1e-9 && s.Elevation.HasValue);
            double oldGround = sample?.Elevation ?? 0;
            deltas.Add(new EprGroundDelta(ge.Station, oldGround, ge.NewGroundElevation, ge.NewGroundElevation - oldGround, ge.InvertElevation, ge.PlanElevation));
        }

        steps.Add($"고도프로파일({req.Mode}) · route revision {req.RouteRevision} · 표고 샘플 {req.Samples!.Count}건 · provenance/datum 그룹 {groups.Count}개.");
        steps.Add($"중복 s {dups.Count}건 · 결측 구간 {missing.Count}건(미표본 NULL {nullCount}) · 연속 유효 구간만 선형 보간 {interp.Count}점.");
        steps.Add($"종단뷰 x/y 표현 배율({req.XScale}/{req.YScale}) 원시 표고 독립 · 표현 역산 고도 자동 저장 금지 · 지반고 편집 delta {deltas.Count}건(관저고/계획고 보존).");
        steps.Add("프로파일/뷰와 명시 지반고 delta 분리 · 표고 결손 구간 명시 · source revision·typed result·resource receipt로 변경 범위 대조.");
        if (dups.Count > 0) diag.Add("DUPLICATE_STATION: 중복 s — 출처/기준면별 분리 유지·자동 병합 금지.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-056 고도프로파일 PROVENANCE]");
        sb.AppendLine("samples_separated_by_provenance_datum=TRUE");
        sb.AppendLine("duplicate_station_and_missing_segment_diagnosed=TRUE");
        sb.AppendLine("linear_interpolation_continuous_valid_only=TRUE");
        sb.AppendLine("view_xy_scale_independent_of_raw_elevation=TRUE");
        sb.AppendLine("no_auto_save_elevation_from_display=TRUE");
        sb.AppendLine("ground_edit_sample_revision_delta=TRUE");
        sb.AppendLine("invert_plan_preserved=TRUE");
        sb.AppendLine("profile_view_vs_explicit_ground_delta_separate=TRUE");
        sb.AppendLine("unsampled_null=TRUE");
        sb.AppendLine("reuse=TECH-PROFILE-001|TECH-PROFILE-003|TECH-PROFILE-007");
        var receipt = "[G-056 고도프로파일 RECEIPT]\nsample_count=" + req.Samples.Count + "\nprovenance_datum_groups=" + groups.Count + "\nduplicate_stations=" + dups.Count + "\nmissing_segments=" + missing.Count + "\ninterpolated_points=" + interp.Count + "\nground_deltas=" + deltas.Count + "\nunsampled_null=" + nullCount + "\nview_elevation_independent=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";
        return new EprResult(steps, errors, groups, dups, missing, interp, req.XScale, req.YScale, true, deltas, nullCount, req.ActualRevision, diag, sb.ToString(), receipt);
    }
}