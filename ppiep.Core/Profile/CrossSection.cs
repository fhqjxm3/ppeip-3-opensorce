using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CseZLineage { OBSERVED, INTERPOLATED, MISSING }
public enum CseSource { SECTION_SAMPLE, PROFILE_WITH_SECTION }
public enum CseOffsetSign { LEFT_NEGATIVE, RIGHT_NEGATIVE }

public sealed record CseSample(double Offset, double? Elevation, CseZLineage Lineage, string Provenance);
public sealed record CseStation(double Station, int Occurrence);
public sealed record CseStationCandidate(double Station, int Occurrence, string SectionRef);

public sealed record CseFrame(
    double OriginX, double OriginY, double PaperUnitMm, double HorizontalScale, double VerticalScale,
    int Direction, double RefOffset, double RefElevation, string Unit, string Crs, string Datum);

public sealed record CseRequest(
    string SourceRevision, string ExpectedRevision, CseSource Source, CseStation Station,
    IReadOnlyList<CseStationCandidate> Sections, IReadOnlyList<CseSample> Samples,
    CseFrame Frame, CseOffsetSign Sign, string GroupName);

public sealed record CsePoint(double Offset, double SignedOffset, double Elevation, double X, double Y, string Lineage, string Provenance);

public sealed record CseResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<CsePoint> Points,
    string GroupId, int GroupCount, IReadOnlyList<string> SourceReferences,
    int ObservedCount, int InterpolatedCount, int MissingCount,
    bool NoFabricatedElevation, bool GroupOnlyOutput, bool SourceReadOnly, bool SignedOffsetOnce,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class CrossSectionEngine
{
    public static CseResult Run(CseRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var pts = new List<CsePoint>();
        var refs = new List<string>();

        var frameIn = req.Frame;
        var fr = frameIn ?? new CseFrame(0, 0, 0, 0, 0, 1, 0, 0, "", "", "");
        var samples = req.Samples ?? new List<CseSample>();
        var sections = req.Sections ?? new List<CseStationCandidate>();

        if (string.IsNullOrWhiteSpace(req.SourceRevision) || req.SourceRevision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: source '{req.SourceRevision}' expected '{req.ExpectedRevision}' — 재대조.");
        if (frameIn == null) errors.Add("SETTINGS_REQUIRED: section frame 없음(축척·용지단위·삽입점·기준).");
        if (fr.HorizontalScale <= 0 || fr.VerticalScale <= 0) errors.Add("INVALID_SCALE: H/V 분모는 양수.");
        if (fr.PaperUnitMm <= 0) errors.Add("INVALID_SCALE: paper-unit factor q(mm/unit) 양수 필요.");
        if (fr.Direction != 1 && fr.Direction != -1) errors.Add("INVALID_SCALE: 삽입 방향은 +1/-1만.");
        if (string.IsNullOrWhiteSpace(fr.Unit)) errors.Add("UNIT_UNKNOWN: 단위 명시 없이는 투영 불가.");
        if (string.IsNullOrWhiteSpace(fr.Crs)) errors.Add("UNKNOWN_FRAME: 좌표계 명시 없이는 frame 해석 금지.");
        if (string.IsNullOrWhiteSpace(fr.Datum)) errors.Add("DATUM_UNKNOWN: 표고 기준면 명시 없이는 투영 금지.");
        if (string.IsNullOrWhiteSpace(req.GroupName)) errors.Add("GROUP_NAME_REQUIRED: 소유 group 이름 명시(익명 group 생성 금지).");

        var atStation = sections.Where(s => Math.Abs(s.Station - req.Station.Station) < 1e-9).ToList();
        if (atStation.Count == 0)
            errors.Add($"MISSING_SECTION: station {req.Station.Station:F3}의 section이 원본에 없음 — 생성 불가(profile만으로 표고 생성 금지).");
        else if (atStation.Count > 1)
        {
            var exact = atStation.Where(s => s.Occurrence == req.Station.Occurrence).ToList();
            if (exact.Count != 1)
                errors.Add("AMBIGUOUS_STATION: station " + req.Station.Station.ToString("F3", CultureInfo.InvariantCulture) +
                    " 후보 " + string.Join("/", atStation.Select(s => "occ" + s.Occurrence + ":" + s.SectionRef)) + " — occurrence 명시 필요.");
            else refs.Add("section=" + exact[0].SectionRef);
        }
        else refs.Add("section=" + atStation[0].SectionRef);

        if (samples.Count == 0)
            errors.Add(req.Source == CseSource.PROFILE_WITH_SECTION
                ? "MISSING_SECTION: source profile만 존재하고 단면 측점이 없음 — 횡단 생성 금지."
                : "MISSING_SECTION: 단면 측점 없음.");

        foreach (var s in samples)
        {
            bool hasZ = s.Elevation.HasValue;
            if (hasZ && s.Lineage == CseZLineage.MISSING)
                errors.Add($"LINEAGE_CONFLICT: offset {s.Offset:F3} 표고가 있는데 lineage MISSING — 모순.");
            if (!hasZ && s.Lineage != CseZLineage.MISSING)
                errors.Add($"LINEAGE_CONFLICT: offset {s.Offset:F3} 표고가 없는데 lineage {s.Lineage} — 모순.");
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(단면 객체·측량자료 출처·축척/단위/frame 확인).");
            return new CseResult(steps, errors, pts, "", 0, refs, 0, 0, 0, true, true, true, true,
                "", req.ExpectedRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        double q = fr.PaperUnitMm;
        int observed = 0, interpolated = 0, missing = 0;
        foreach (var s in samples.OrderBy(x => x.Offset))
        {
            if (!s.Elevation.HasValue) { missing++; continue; }
            if (s.Lineage == CseZLineage.OBSERVED) observed++;
            else if (s.Lineage == CseZLineage.INTERPOLATED) interpolated++;
            double signed = req.Sign == CseOffsetSign.RIGHT_NEGATIVE ? -s.Offset : s.Offset;
            double x = fr.OriginX + fr.Direction * q * (signed - fr.RefOffset) / fr.HorizontalScale;
            double y = fr.OriginY + q * (s.Elevation.Value - fr.RefElevation) / fr.VerticalScale;
            pts.Add(new CsePoint(s.Offset, signed, s.Elevation.Value, x, y, s.Lineage.ToString(), s.Provenance ?? ""));
        }

        string groupId = "XS:" + req.GroupName + ":" + req.Station.Station.ToString("F3", CultureInfo.InvariantCulture) +
            ":G" + req.Station.Occurrence.ToString("D3", CultureInfo.InvariantCulture);
        refs.Add("source_revision=" + req.ExpectedRevision);
        refs.Add("station=" + req.Station.Station.ToString("F3", CultureInfo.InvariantCulture) + " occ" + req.Station.Occurrence);

        steps.Add($"단일횡단(CREATE·{req.Source}) · station {req.Station.Station:F3} occ {req.Station.Occurrence} · section '{string.Join(",", refs)}'.");
        steps.Add($"H/V 1:{fr.HorizontalScale:F3}/1:{fr.VerticalScale:F3}·q={q:F3}·방향 {fr.Direction:+0;-0}·부호 규약 {req.Sign} — signed offset 변환 1회(스큐 일반식 UNKNOWN·보류).");
        steps.Add($"소유 group 1개('{groupId}') · 정점 {pts.Count}(관측 {observed}/보간 {interpolated}/결측 {missing}) · profile 표고로 section 표고 생성 없음.");
        steps.Add("HS 실제 출력물 종류·활성 시트 요구·횡단 입력 열·기본값 UNKNOWN — 추정 금지(원제품 동작 주장하지 않음).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-094 단일횡단 PROVENANCE]");
        sb.AppendLine("no_section_elevation_fabricated_from_profile=TRUE");
        sb.AppendLine("explicit_offset_sign_convention=TRUE");
        sb.AppendLine("group_only_output_updates=TRUE");
        sb.AppendLine("source_read_only=TRUE");
        sb.AppendLine("signed_offset_converted_once=TRUE");
        sb.AppendLine("z_lineage_recorded=TRUE");
        sb.AppendLine("single_owned_group_only=TRUE");
        sb.AppendLine("reuse=TECH-PROFILE-008|TECH-PROFILE-010");

        var manifest = "[SINGLECROSS MANIFEST]\nsource=" + req.Source + "\nstation=" + req.Station.Station.ToString("F3", CultureInfo.InvariantCulture) +
            "\noccurrence=" + req.Station.Occurrence + "\ngroup=" + groupId + "\ngroups=1\npoints=" + pts.Count +
            "\nobserved=" + observed + "\ninterpolated=" + interpolated + "\nmissing=" + missing +
            "\nsign=" + req.Sign + "\nunit=" + fr.Unit + "\ncrs=" + fr.Crs + "\ndatum=" + fr.Datum;

        var receipt = "[G-094 단일횡단 RECEIPT]\ngroup_count=1\ngroup_id=" + groupId +
            "\npoint_count=" + pts.Count + "\ncommit_state=NOT_APPLIED(plan only)\ncreated_scope=OWNED_SECTION_GROUP_ONLY" +
            "\nsource_read_only=TRUE\nundo_scope=CREATED_GROUP_ONLY\nauto_retry=FALSE\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new CseResult(steps, errors, pts, groupId, 1, refs, observed, interpolated, missing,
            true, true, true, true, manifest, req.ExpectedRevision, sb.ToString(), receipt);
    }
}
