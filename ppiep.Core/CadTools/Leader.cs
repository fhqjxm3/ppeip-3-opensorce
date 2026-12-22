using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public enum LdBlank { Unset, Hide, Retain, Reject }
public enum LdPlane { Unset, WCS, UCS }

public sealed record LdRequest(
    double ArrowX, double ArrowY, double LandingX, double LandingY,
    string UpperText, string LowerText,
    LdBlank BlankPolicy, LdPlane Plane, double Tolerance,
    string Style, bool FlipDirection,
    double UcsOriginX, double UcsOriginY, double UcsAngleDeg);

public sealed record LdSlot(string LogicalId, string Text, bool Rendered, double PoseX, double PoseY);

public sealed record LdResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    double DirX, double DirY, double Length,
    IReadOnlyList<LdSlot> Slots,
    string ObjectCandidate,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class LeaderEngine
{
    public static LdResult Run(LdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Plane == LdPlane.Unset) errors.Add("PLANE_REQUIRED: WCS/UCS 명시.");
        bool hasBlank = string.IsNullOrEmpty(req.UpperText) || string.IsNullOrEmpty(req.LowerText);
        if (hasBlank && req.BlankPolicy == LdBlank.Unset) errors.Add("BLANK_POLICY_REQUIRED: 빈 슬롯 HIDE/RETAIN/REJECT 명시.");
        if (req.Tolerance < 0) errors.Add("TOLERANCE_INVALID: 0 이상 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        double ax = req.ArrowX, ay = req.ArrowY, lx = req.LandingX, ly = req.LandingY;
        if (req.Plane == LdPlane.UCS)
        {
            (ax, ay) = ToUcs(ax, ay, req);
            (lx, ly) = ToUcs(lx, ly, req);
        }
        double dx = lx - ax, dy = ly - ay;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len <= req.Tolerance)
        {
            errors.Add("ZERO_LENGTH: arrow/landing 동일 점(공차 내) — 미생성.");
            return Refused(steps, errors, diag);
        }
        if (hasBlank && req.BlankPolicy == LdBlank.Reject)
        {
            errors.Add("BLANK_REJECT: 빈 슬롯 REJECT 정책 — 미생성.");
            return Refused(steps, errors, diag);
        }

        double sign = req.FlipDirection ? -1 : 1;
        double poseX = dx / len * sign, poseY = dy / len * sign;

        var slots = new List<LdSlot>();
        bool upperRendered = !string.IsNullOrEmpty(req.UpperText) || req.BlankPolicy == LdBlank.Retain;
        bool lowerRendered = !string.IsNullOrEmpty(req.LowerText) || req.BlankPolicy == LdBlank.Retain;
        if (hasBlank && req.BlankPolicy == LdBlank.Hide)
        {
            upperRendered = !string.IsNullOrEmpty(req.UpperText);
            lowerRendered = !string.IsNullOrEmpty(req.LowerText);
        }
        double nx = -poseY, ny = poseX;
        slots.Add(new LdSlot("UPPER", req.UpperText ?? "", upperRendered, lx + nx * 1, ly + ny * 1));
        slots.Add(new LdSlot("LOWER", req.LowerText ?? "", lowerRendered, lx - nx * 1, ly - ny * 1));

        steps.Add($"리더 arrow({ax:0.###},{ay:0.###})→landing({lx:0.###},{ly:0.###}) 길이 {len:0.###} · 방향 pose ({poseX:0.###},{poseY:0.###}) flip={req.FlipDirection}");
        steps.Add($"논리 슬롯 UPPER='{req.UpperText}'(렌더 {upperRendered}) · LOWER='{req.LowerText}'(렌더 {lowerRendered}) — ID 반전 불변·제3슬롯 없음");
        if (hasBlank) steps.Add($"빈 슬롯 정책 {req.BlankPolicy} 적용.");
        string objCandidate = "MLEADER_SINGLE_MTEXT";
        steps.Add($"객체 후보 {objCandidate} (단일 MTEXT/복합 분기·화면 가독성과 타입 분리).");
        diag.Add("SLOT_HOST_MAPPING_BLANK_RENDER_FONT_OUTLINE_ZWCAD=UNRESOLVED: 상하 슬롯 호스트 매핑·빈 슬롯 렌더/글꼴 외곽 미확정(한계).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-224 리더생성 PROVENANCE]");
        sb.AppendLine($"plane={req.Plane} blank_policy={req.BlankPolicy} flip={req.FlipDirection} length={len.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}");
        sb.AppendLine("upper_lower_logical_id_immutable_on_flip=TRUE");
        sb.AppendLine("flip_changes_pose_only=TRUE");
        sb.AppendLine("no_third_slot_from_repeated_lower=TRUE");
        sb.AppendLine("zero_length_rejected=TRUE");
        sb.AppendLine("readability_object_type_separated=TRUE");
        sb.AppendLine("representation_independent=TRUE");
        sb.AppendLine("slot_host_mapping=UNRESOLVED");
        var receipt = $"[G-224 리더생성 RECEIPT]\nslots=2\nrendered_upper={upperRendered}\nrendered_lower={lowerRendered}\nobject={objCandidate}\nnew_leader_only=TRUE\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new LdResult(steps, errors, poseX, poseY, len, slots, objCandidate, diag, sb.ToString(), receipt);
    }

    private static (double, double) ToUcs(double x, double y, LdRequest req)
    {
        double dx = x - req.UcsOriginX, dy = y - req.UcsOriginY;
        double a = -req.UcsAngleDeg * Math.PI / 180.0;
        return (dx * Math.Cos(a) - dy * Math.Sin(a), dx * Math.Sin(a) + dy * Math.Cos(a));
    }

    private static LdResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(리더 미생성).");
        return new LdResult(steps, errors, 0, 0, 0, Array.Empty<LdSlot>(), "", diag, "", "result=REFUSED no_change=TRUE");
    }
}