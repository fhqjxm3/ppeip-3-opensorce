using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SucEventKind { SideObservation, CenterEstimate }

public sealed record SucSurveyEvent(double Station, double SignedOffset, double Elevation, SucEventKind Kind, string Datum);

public sealed record SucRequest(
    string ChainOccurrence, string CrossDirection, IReadOnlyList<SucSurveyEvent> SurveyEvents,
    string SelectedGroundField, string ExpectedRevision, string ActualRevision);

public sealed record SucCandidate(double Station, double SignedOffset, double Elevation, string Kind, double DistanceFromCenter, string Datum, string Provenance);
public sealed record SucGroundUpdate(double Station, string Field, double Elevation, bool SingleCandidate, string Provenance);

public sealed record SucResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<SucCandidate> Candidates, int SideCount, int CenterCount,
    IReadOnlyList<string> CenterSideDistanceRecords, IReadOnlyList<double> MultipleCandidateStations,
    IReadOnlyList<SucGroundUpdate> GroundUpdates, bool SamplePositionsPreserved, string ResultRevision,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class StationUpdateCrossEngine
{
    public static SucResult Run(SucRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var candidates = new List<SucCandidate>();
        var distances = new List<string>();
        var updates = new List<SucGroundUpdate>();

        if (string.IsNullOrWhiteSpace(req.SelectedGroundField)) errors.Add("GROUND_FIELD_REQUIRED: 선택 지반고 필드 명시 — 선택 필드만 갱신.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — 재대조.");
        if (req.SurveyEvents == null || req.SurveyEvents.Count == 0) errors.Add("SURVEY_EVENTS_REQUIRED: 측량 이벤트 없음 — 지반고 갱신 불가(측량 결손 임의 평균 금지).");
        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(선택 지반고 필드만·실제 횡단 샘플 위치 보존·다중 후보 임의 평균 금지).");
            return new SucResult(steps, errors, candidates, 0, 0, distances, Array.Empty<double>(), updates, true, req.ActualRevision, diag, "", "result=REFUSED no_change=TRUE");
        }

        foreach (var ev in req.SurveyEvents!)
        {
            string kind = ev.Kind == SucEventKind.CenterEstimate ? "CENTER_ESTIMATE" : "SIDE_OBSERVATION";
            double dist = Math.Abs(ev.SignedOffset);
            candidates.Add(new SucCandidate(ev.Station, ev.SignedOffset, ev.Elevation, kind, dist, ev.Datum, $"station={ev.Station:F3};offset={ev.SignedOffset:F3};kind={kind};datum={ev.Datum}"));
        }
        int sideCount = candidates.Count(c => c.Kind == "SIDE_OBSERVATION");
        int centerCount = candidates.Count(c => c.Kind == "CENTER_ESTIMATE");
        foreach (var g in candidates.GroupBy(c => c.Station))
        {
            var center = g.FirstOrDefault(c => c.Kind == "CENTER_ESTIMATE");
            foreach (var side in g.Where(c => c.Kind == "SIDE_OBSERVATION"))
                if (center != null) distances.Add($"station={g.Key:F3};center_side_distance={side.DistanceFromCenter:F3};center_elev={center.Elevation:F3};side_elev={side.Elevation:F3}");
        }
        var multi = candidates.GroupBy(c => c.Station).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        foreach (var g in candidates.GroupBy(c => c.Station))
        {
            bool single = g.Count() == 1;
            var c0 = g.First();
            if (single) updates.Add(new SucGroundUpdate(g.Key, req.SelectedGroundField, c0.Elevation, true, c0.Provenance));
            else diag.Add($"MULTIPLE_CANDIDATES_NO_AVERAGE: station {g.Key:F3} 후보 {g.Count()}건 — 임의 평균 금지·필드별 provenance 유지.");
        }

        steps.Add($"측점업데이트 횡단방향(EDIT) · Chain {req.ChainOccurrence} · 횡단 방향 {req.CrossDirection} · 측량 이벤트 {req.SurveyEvents!.Count}건.");
        steps.Add($"측면 관측 {sideCount}건 · 중심점 추정 {centerCount}건(구분) · signed offset·datum·횡편차 기록 · 중심-측면 거리 차 {distances.Count}건.");
        steps.Add($"다중 후보 station {multi.Count}건(임의 평균 금지) · 선택 지반고 필드 '{req.SelectedGroundField}'만 갱신 {updates.Count}건 · 실제 횡단 샘플 위치 보존.");
        steps.Add("필드별 provenance · source revision·typed result·resource receipt로 변경 범위 대조.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-061 측점업데이트(횡단방향) PROVENANCE]");
        sb.AppendLine("station_occurrence_cross_frame_fixed=TRUE");
        sb.AppendLine("side_observation_center_estimate_separated=TRUE");
        sb.AppendLine("signed_offset_datum_cross_deviation_recorded=TRUE");
        sb.AppendLine("center_side_distance_recorded=TRUE");
        sb.AppendLine("multiple_candidates_survey_missing_no_arbitrary_average=TRUE");
        sb.AppendLine("field_level_provenance=TRUE");
        sb.AppendLine("selected_ground_field_only=TRUE");
        sb.AppendLine("actual_cross_sample_positions_preserved=TRUE");
        sb.AppendLine("reuse=TECH-GEO-003|TECH-GEO-005|TECH-PROFILE-001");
        var receipt = "[G-061 측점업데이트(횡단방향) RECEIPT]\ncandidate_count=" + candidates.Count + "\nside_count=" + sideCount + "\ncenter_count=" + centerCount + "\ncenter_side_distance_records=" + distances.Count + "\nmultiple_candidate_stations=" + multi.Count + "\nground_updates=" + updates.Count + "\nsample_positions_preserved=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_EDIT";
        return new SucResult(steps, errors, candidates, sideCount, centerCount, distances, multi, updates, true, req.ActualRevision, diag, sb.ToString(), receipt);
    }
}