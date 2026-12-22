using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record PflFrame(
    double OriginX, double OriginY, double PaperUnitMm, double HorizontalScale, double VerticalScale,
    int Direction, double RefStation, double RefElevation, string Unit, string Crs);

public sealed record PflSample(double Station, double Elevation);

public sealed record PflRequest(
    string SourceRevision, string ExpectedRevision, double DatumZ0, double TickStep, int MaxTicks,
    double StationMin, double StationMax, IReadOnlyList<PflSample> Samples, PflFrame Frame, string LabelFormat);

public sealed record PflTick(
    int Index, double Elevation, double XStart, double XEnd, double Y, string Label, string EntityId);

public sealed record PflResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<PflTick> Ticks,
    bool PaperMmConversionOnce, bool HeightsUnchanged, bool TickRangeFinite, int TickCount,
    string InverseMetadata, string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class ProfileLevelEngine
{
    public static PflResult Run(PflRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var ticks = new List<PflTick>();
        var frameIn = req.Frame;
        var fr = frameIn ?? new PflFrame(0, 0, 0, 0, 0, 1, 0, 0, "", "");

        if (frameIn == null) errors.Add("SETTINGS_REQUIRED: plot frame 없음(축척·용지단위·삽입점·기준점).");
        if (string.IsNullOrWhiteSpace(req.SourceRevision) || req.SourceRevision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: source '{req.SourceRevision}' expected '{req.ExpectedRevision}' — 재대조.");
        if (fr.HorizontalScale <= 0 || fr.VerticalScale <= 0) errors.Add("INVALID_SCALE: H/V 분모는 양수.");
        if (fr.PaperUnitMm <= 0) errors.Add("INVALID_SCALE: 용지 단위 환산계수 q(mm/unit)는 양수.");
        if (fr.Direction != 1 && fr.Direction != -1) errors.Add("INVALID_DIRECTION: 방향은 +1/-1만.");
        if (string.IsNullOrWhiteSpace(fr.Unit)) errors.Add("UNIT_UNKNOWN: 단위 명시 없이는 레벨 라벨 생성 금지.");
        if (string.IsNullOrWhiteSpace(fr.Crs)) errors.Add("UNKNOWN_CRS: 좌표계 명시 없이는 프레임 해석 금지.");
        if (req.TickStep <= 0) errors.Add("INVALID_SCALE: tick step(고도 간격)은 양수 명시.");
        if (req.MaxTicks <= 0) errors.Add("TICK_LIMIT: 최대 tick 수(양의 정수) 명시 — 무제한 생성 금지.");
        if (req.StationMax <= req.StationMin) errors.Add("INVALID_RANGE: station 구간 최대 > 최소 여야 한다.");
        if (string.IsNullOrWhiteSpace(req.LabelFormat)) errors.Add("LABEL_FORMAT_REQUIRED: 라벨 서식(F2 등) 명시.");
        var samples = req.Samples ?? new List<PflSample>();
        if (samples.Count == 0) errors.Add("MISSING_SAMPLE: 표고 표본 없음 — 레벨 범위 산정 불가.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(축척·datum/tick step·서식·범위 확인).");
            return new PflResult(steps, errors, ticks, true, true, true, 0, "", "", req.ExpectedRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        double zMin = samples.Min(s => s.Elevation), zMax = samples.Max(s => s.Elevation);
        double step = req.TickStep;
        int iStart = (int)Math.Ceiling((zMin - req.DatumZ0) / step - 1e-12);
        int iEnd = (int)Math.Floor((zMax - req.DatumZ0) / step + 1e-12);
        int count = iEnd - iStart + 1;
        if (count <= 0)
        {
            errors.Add($"TICK_LIMIT: 표고 범위[{zMin:F3},{zMax:F3}]에 step {step:F3} 격자가 없음 — 간격/기준 재확인.");
            steps.Add("거절: 유효 tick 0 — 무변경.");
            return new PflResult(steps, errors, ticks, true, true, true, 0, "", "", req.ExpectedRevision, "result=REFUSED no_change=TRUE", "");
        }
        if (count > req.MaxTicks)
        {
            errors.Add($"TICK_LIMIT: tick {count}건 > 최대 {req.MaxTicks} — 자동 축소 금지(간격/한도 명시 변경).");
            steps.Add("거절: TICK_LIMIT — 무변경(임의 truncation 금지).");
            return new PflResult(steps, errors, ticks, true, true, true, 0, "", "", req.ExpectedRevision, "result=REFUSED no_change=TRUE", "");
        }

        double q = fr.PaperUnitMm;
        double xStart = fr.OriginX + fr.Direction * q * (req.StationMin - fr.RefStation) / fr.HorizontalScale;
        double xEnd = fr.OriginX + fr.Direction * q * (req.StationMax - fr.RefStation) / fr.HorizontalScale;
        for (int i = iStart; i <= iEnd; i++)
        {
            double z = req.DatumZ0 + i * step;
            double y = fr.OriginY + q * (z - fr.RefElevation) / fr.VerticalScale;
            string label = z.ToString(req.LabelFormat, CultureInfo.InvariantCulture);
            ticks.Add(new PflTick(i, z, xStart, xEnd, y, label,
                "LVL:" + i.ToString(CultureInfo.InvariantCulture) + ":" + ticks.Count.ToString("D4", CultureInfo.InvariantCulture)));
        }

        string inverse = "z = z_ref + (y - y0)*V/q ; s = s_ref + (x - x0)*H/(dir*q)";
        steps.Add($"종단레벨(CREATE) · 표고 범위[{zMin:F3},{zMax:F3}] · datum Z0={req.DatumZ0:F3} · step {step:F3} → index {iStart}..{iEnd}({count}건, 최대 {req.MaxTicks}).");
        steps.Add($"종이 mm 변환 1회: x=x0+dir*q*(s-s0)/H, y=y0+q*(z-z0)/V (q={q:F3}, H1:{fr.HorizontalScale:F3}, V1:{fr.VerticalScale:F3}, dir {fr.Direction:+0;-0}).");
        steps.Add($"레벨 라벨/틱 표현만 추가 — 표고·거리 원본 불변 · inverse metadata 보존('{inverse}').");
        steps.Add("눈금 간격/출력 좌표 단위/옵션 별칭 인식은 원문에 없음 → UNKNOWN(추정 금지).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-084 종단레벨 PROVENANCE]");
        sb.AppendLine("paper_mm_conversion_exactly_once=TRUE");
        sb.AppendLine("h_v_positive_enforced=TRUE");
        sb.AppendLine("levels_do_not_change_heights=TRUE");
        sb.AppendLine("tick_range_finite_and_limited=TRUE");
        sb.AppendLine("inverse_transform_metadata_preserved=TRUE");
        sb.AppendLine("labels_and_ticks_only=TRUE");
        sb.AppendLine("reuse=TECH-PROFILE-006|TECH-PROFILE-008|TECH-UNIT-001");

        var manifest = "[PROFILELEVEL MANIFEST]\nstation_range=" + req.StationMin.ToString("F3", CultureInfo.InvariantCulture) + ".." + req.StationMax.ToString("F3", CultureInfo.InvariantCulture) +
            "\ndatum_z0=" + req.DatumZ0.ToString("F3", CultureInfo.InvariantCulture) + "\ntick_step=" + step.ToString("F3", CultureInfo.InvariantCulture) +
            "\nindex=" + iStart + ".." + iEnd + "\nticks=" + count + "\nlabel_format=" + req.LabelFormat + "\nunit=" + fr.Unit;

        var receipt = "[G-084 종단레벨 RECEIPT]\ntick_count=" + count + "\nindex_from=" + iStart + "\nindex_to=" + iEnd +
            "\ncommit_state=NOT_APPLIED(plan only)\ncreated_scope=LEVEL_TICK_LABELS_ONLY\nsource_heights_unchanged=TRUE" +
            "\nundo_scope=CREATED_TICKS_ONLY\nauto_retry=FALSE\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new PflResult(steps, errors, ticks, true, true, true, count, inverse, manifest, req.ExpectedRevision,
            sb.ToString(), receipt);
    }
}