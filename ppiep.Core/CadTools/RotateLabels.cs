using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum RtlLabelKind { TEXT, MTEXT, MLEADER, INSERT }
public enum RtlAnglePolicy { ABSOLUTE, RELATIVE }

public sealed record RtlVec3(double X, double Y, double Z);

public sealed record RtlLabel(string Handle, RtlLabelKind Kind, double CurrentRotationDeg, RtlVec3 Anchor);

public sealed record RtlRequest(
    string ExpectedRevision, string ActualRevision, RtlVec3 Point1, RtlVec3 Point2,
    RtlVec3 PlaneU, RtlVec3 PlaneV, RtlAnglePolicy Policy, bool KeepUpright,
    IReadOnlyList<RtlLabel> Labels);

public sealed record RtlLabelResult(string Handle, RtlLabelKind Kind, double OldRotation, double NewRotation, bool UprightFlipped, bool Applied, string Exception);

public sealed record RtlResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<RtlLabelResult> Labels,
    double HeadingDeg, bool AbsolutePolicy, bool AnchorPreserved, bool ProjectionApplied, bool ZeroRejected,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class RotateLabelsEngine
{
    public static RtlResult Run(RtlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var results = new List<RtlLabelResult>();
        var labels = req.Labels ?? new List<RtlLabel>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_GEOMETRY: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (labels.Count == 0) errors.Add("UNSUPPORTED_LABEL: 선택 라벨 없음.");
        var u = req.PlaneU ?? new RtlVec3(0, 0, 0);
        var v = req.PlaneV ?? new RtlVec3(0, 0, 0);
        if (Norm(u) <= 1e-12 || Norm(v) <= 1e-12)
            errors.Add("UNSUPPORTED_LABEL: view plane basis(u/v) 미확정 — 투영 불가(추정 금지).");

        double heading = 0;
        bool zero = false;
        if (errors.Count == 0)
        {
            double dx = req.Point2.X - req.Point1.X, dy = req.Point2.Y - req.Point1.Y, dz = req.Point2.Z - req.Point1.Z;
            double cu = (dx * u.X + dy * u.Y + dz * u.Z) / Norm(u);
            double cv = (dx * v.X + dy * v.Y + dz * v.Z) / Norm(v);
            if (Math.Abs(cu) <= 1e-12 && Math.Abs(cv) <= 1e-12)
            {
                zero = true;
                errors.Add("ZERO_DIRECTION: 두 기준점의 plane 투영 벡터가 0 — 방향 정의 불가(임의 각도 금지).");
            }
            else
            {
                heading = Math.Atan2(cv, cu) * 180.0 / Math.PI;
                if (heading < 0) heading += 360.0;
            }
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·plane basis·비영 방향 확인).");
            return new RtlResult(steps, errors, results, heading, req.Policy == RtlAnglePolicy.ABSOLUTE,
                true, true, zero, "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        foreach (var l in labels)
        {
            if (string.IsNullOrWhiteSpace(l.Handle))
            {
                results.Add(new RtlLabelResult("", l.Kind, l.CurrentRotationDeg, l.CurrentRotationDeg, false, false, "UNSUPPORTED_LABEL(handle 없음)"));
                continue;
            }
            double target = req.Policy == RtlAnglePolicy.ABSOLUTE
                ? heading
                : l.CurrentRotationDeg + heading;
            target = ((target % 360.0) + 360.0) % 360.0;
            bool flipped = false;
            if (req.KeepUpright && target > 90.0 && target < 270.0)
            {
                target = (target + 180.0) % 360.0;
                flipped = true;
            }
            results.Add(new RtlLabelResult(l.Handle, l.Kind, l.CurrentRotationDeg, target, flipped, true, ""));
        }

        steps.Add($"라벨회전(EDIT) · 기준점 ({Fmt(req.Point1.X)},{Fmt(req.Point1.Y)},{Fmt(req.Point1.Z)})→({Fmt(req.Point2.X)},{Fmt(req.Point2.Y)},{Fmt(req.Point2.Z)}) · plane 투영 heading {heading:F3}도.");
        steps.Add($"정책 {req.Policy} · 가독성 upright {(req.KeepUpright ? "적용(90~270도에서 180도 보정)" : "미적용")} · 라벨 {results.Count}건(적용 {results.Count(r => r.Applied)}).");
        steps.Add("anchor/내용/속성 의미 유지 · 기준점·예외 기록 · 물리 geometry 불변.");
        steps.Add("RotateLabel 별칭·실제 명령 등록·UCS/회전 기준·속성 처리 UNKNOWN → 추정 금지.");

        var sb = new StringBuilder();
        sb.AppendLine("[C-047 라벨회전 PROVENANCE]");
        sb.AppendLine("vector_defines_heading_only_after_plane_projection=TRUE");
        sb.AppendLine("zero_direction_rejected=TRUE");
        sb.AppendLine("absolute_vs_relative_explicit=TRUE");
        sb.AppendLine("anchor_and_content_preserved=TRUE");
        sb.AppendLine("exceptions_recorded_per_label=TRUE");
        sb.AppendLine("reuse=TECH-CAD-003");

        var manifest = "[LABELROTATE MANIFEST]\np1=" + Fmt(req.Point1.X) + "," + Fmt(req.Point1.Y) + "," + Fmt(req.Point1.Z) +
            "\np2=" + Fmt(req.Point2.X) + "," + Fmt(req.Point2.Y) + "," + Fmt(req.Point2.Z) +
            "\nheading=" + heading.ToString("F3", CultureInfo.InvariantCulture) +
            "\npolicy=" + req.Policy + "\nkeep_upright=" + req.KeepUpright +
            "\nlabels=" + results.Count + "\napplied=" + results.Count(r => r.Applied) +
            "\nexceptions=" + results.Count(r => !r.Applied);

        var receipt = "[C-047 라벨회전 RECEIPT]\nplanned_labels=" + results.Count(r => r.Applied) +
            "\nwrite_scope=SELECTED_LABEL_ROTATION_ONLY\nanchors_unchanged=TRUE\ncontent_unchanged=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new RtlResult(steps, errors, results, heading, req.Policy == RtlAnglePolicy.ABSOLUTE,
            true, true, zero, manifest, req.ActualRevision, sb.ToString(), receipt);
    }

    private static double Norm(RtlVec3 a) => Math.Sqrt(a.X * a.X + a.Y * a.Y + a.Z * a.Z);
    private static string Fmt(double v) => v.ToString("F3", CultureInfo.InvariantCulture);
}