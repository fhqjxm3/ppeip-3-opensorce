using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum MlgRole { PATH, LANDING, TEXT_EXTENT, UNKNOWN }
public enum MlgUnit { MM, M, CM }

public sealed record MlgPoint(double X, double Y, double Z);

public sealed record MlgSegment(
    MlgRole Role, IReadOnlyList<MlgPoint> Points, bool IsArc,
    double? ArcRadius, double? ArcSweepDeg, double? ArcLength);

public sealed record MlgRequest(
    string ExpectedRevision, string ActualRevision,
    IReadOnlyList<MlgSegment> Segments, string UnitText, OdrDistanceMetric Metric,
    int Decimals, string LabelSlotHandle, string CurrentLabelText, string ExpectedCurrentLabelText);

public sealed record MlgExclusion(MlgRole Role, string Reason);

public sealed record MlgResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<MlgExclusion> Excluded,
    double RawLength, string DisplayLength, string PreviousLabel, string NewLabel,
    bool MeasuredPathOnly, bool ArcNotChords, bool RoundedLast, bool RawLengthPreserved, bool BeforeImageCaptured,
    string Manifest, string Provenance, string Receipt);

public static class DrainLengthLabelEngine
{
    private static readonly Dictionary<string, MlgUnit> UnitMap = new(StringComparer.OrdinalIgnoreCase)
    {
        { "mm", MlgUnit.MM }, { "m", MlgUnit.M }, { "cm", MlgUnit.CM }
    };

    public static MlgResult Run(MlgRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var excluded = new List<MlgExclusion>();
        var segs = req.Segments ?? new List<MlgSegment>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.UnitText) || !UnitMap.ContainsKey(req.UnitText.Trim()))
            errors.Add($"UNKNOWN_UNIT: 단위 '{req.UnitText}' 미지원(mm/m/cm만) — 임의 단위 가정 금지.");
        if (string.IsNullOrWhiteSpace(req.LabelSlotHandle))
            errors.Add("UNKNOWN_PATH_ROLE: 길이 표기 슬롯(리더) 미지정.");
        if (!string.IsNullOrEmpty(req.ExpectedCurrentLabelText) && req.ExpectedCurrentLabelText != (req.CurrentLabelText ?? ""))
            errors.Add("CONCURRENT_MODIFICATION: 리더 슬롯 현재값이 기대값과 다름 — 동시 사용자 수정 보존(덮어쓰기 금지).");

        if (segs.Any(s => s.Role == MlgRole.UNKNOWN))
            errors.Add("UNKNOWN_PATH_ROLE: 경로 role 미확정 세그먼트 포함 — 측정 대상 불명(추정 금지).");
        if (!segs.Any(s => s.Role == MlgRole.PATH))
            errors.Add("UNKNOWN_PATH_ROLE: 실제 경로(PATH) 세그먼트 없음 — 길이 미산출.");

        double total = 0;
        bool arcUsed = false;
        bool anyArcChordable = false;
        if (errors.Count == 0)
        {
            foreach (var s in segs)
            {
                if (s.Role != MlgRole.PATH)
                {
                    excluded.Add(new MlgExclusion(s.Role, s.Role == MlgRole.LANDING ? "landing 제외" : "글자 extents 제외"));
                    continue;
                }
                if (s.IsArc)
                {
                    double? len = s.ArcLength;
                    if (len == null && s.ArcRadius.HasValue && s.ArcSweepDeg.HasValue)
                        len = Math.Abs(s.ArcRadius.Value) * Math.Abs(s.ArcSweepDeg.Value) * Math.PI / 180.0;
                    if (len == null)
                    {
                        anyArcChordable = true;
                        errors.Add("ARC_LENGTH_UNAVAILABLE: 호 세그먼트의 길이/반경·각 미제공 — 현 길이로 치환 금지(거절).");
                        continue;
                    }
                    total += len.Value;
                    arcUsed = true;
                }
                else
                {
                    for (int i = 1; i < (s.Points?.Count ?? 0); i++) total += Dist(s.Points![i - 1], s.Points[i], req.Metric);
                }
            }
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(role·revision·단위·호 길이·동시 수정 확인).");
            return new MlgResult(steps, errors, excluded, total, "", req.CurrentLabelText ?? "", "",
                true, true, true, true, false, "", "result=REFUSED no_change=TRUE", "");
        }

        var unit = UnitMap[req.UnitText.Trim()];
        string unitSuffix = unit == MlgUnit.MM ? "mm" : unit == MlgUnit.M ? "m" : "cm";
        double rounded = Math.Round(total, req.Decimals, MidpointRounding.AwayFromZero);
        string display = rounded.ToString("F" + req.Decimals, CultureInfo.InvariantCulture) + " " + unitSuffix;

        steps.Add($"배수설비길이표기(EDIT) · PATH 측정 {total:F6}{unitSuffix} · 표시 '{display}' (소수 {req.Decimals}자리, 반올림은 마지막 1회).");
        steps.Add($"제외 {excluded.Count}건(landing/글자 extents) · metric {req.Metric} · 호 사용={arcUsed}(현 치환 없음).");
        steps.Add($"리더 슬롯 '{req.LabelSlotHandle}'만 변경 · raw 길이/선형 불변 · before-image '{req.CurrentLabelText}' 보존(복구 후보).");

        var prov = new StringBuilder();
        prov.AppendLine("[G-119 배수설비길이표기 PROVENANCE]");
        prov.AppendLine("measure_path_role_only=TRUE");
        prov.AppendLine("landing_and_text_extent_excluded=TRUE");
        prov.AppendLine("unknown_path_yields_no_length=TRUE");
        prov.AppendLine("arc_length_never_replaced_by_chord=TRUE");
        prov.AppendLine("rounding_applied_last_only=TRUE");
        prov.AppendLine("selected_label_slot_only=TRUE");
        prov.AppendLine("reuse=TECH-CAD-003|TECH-MEASUREMENTAGG-001|TECH-TRACE-DIST-001|TECH-UNIT-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-119.md 로컬 미존재)");

        var manifest = "[DRAINLENGTHLABEL MANIFEST]\nraw_length=" + total.ToString("F6", CultureInfo.InvariantCulture) + unitSuffix +
            "\ndisplay=" + display + "\nmetric=" + req.Metric + "\ndecimals=" + req.Decimals +
            "\nsegments=" + (req.Segments?.Count ?? 0) + "\nexcluded=" + excluded.Count +
            "\nslot=" + req.LabelSlotHandle + "\narc_used=" + arcUsed;

        var receipt = "[G-119 배수설비길이표기 RECEIPT]\nplanned_label_changes=1" +
            "\nwrite_scope=SELECTED_LABEL_LENGTH_SLOT_ONLY\nraw_length_unchanged=TRUE\nlinear_geometry_unchanged=TRUE" +
            "\nbefore_image=" + (req.CurrentLabelText ?? "") +
            "\nrecovery=BEFORE_IMAGE_RESTORE_CANDIDATE(preserve_concurrent_edits)" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_EDIT";

        return new MlgResult(steps, errors, excluded, total, display, req.CurrentLabelText ?? "", display,
            true, !anyArcChordable, true, true, true, manifest, prov.ToString(), receipt);
    }

    private static double Dist(MlgPoint a, MlgPoint b, OdrDistanceMetric metric)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return metric == OdrDistanceMetric.PLANAR_2D ? Math.Sqrt(dx * dx + dy * dy) : Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}