using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LrfLabelKind { MLEADER, INSERT }
public enum LrfAxis { VERTICAL_X, HORIZONTAL_Y }
public enum LrfLegibility { KEEP_READABLE, ALLOW_MIRRORED_TEXT }

public sealed record LrfPoint(double X, double Y);

public sealed record LrfRequest(
    LrfLabelKind Kind, string LabelHandle, string ExpectedRevision, string ActualRevision,
    LrfPoint Anchor, LrfPoint Placement, double RotationDeg, string TextAlignment,
    LrfAxis Axis, LrfLegibility Legibility, bool GlyphMirror, IReadOnlyList<LrfPoint> LeaderPoints);

public sealed record LrfChange(string Field, string OldValue, string NewValue);
public sealed record LrfResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<LrfChange> Changes,
    LrfPoint ReflectedPlacement, double ReflectedRotation, string ReflectedAlignment,
    int LeaderPointCount, bool AnchorFixed, bool RouteOrderPreserved, bool PlacementOnlyWhenReadable,
    bool GlyphMirrorSeparate, bool IdempotentUnderSameFrame,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class LabelReflectEngine
{
    public static LrfResult Run(LrfRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var changes = new List<LrfChange>();

        var anchor = req.Anchor;
        var place = req.Placement;
        var leader = req.LeaderPoints ?? new List<LrfPoint>();

        if (anchor == null || double.IsNaN(anchor.X) || double.IsNaN(anchor.Y))
            errors.Add("PIVOT_UNKNOWN: 리더 시작점(anchor) 미확정 — 반사 기준 없음(추정 금지).");
        if (place == null || double.IsNaN(place.X) || double.IsNaN(place.Y))
            errors.Add("PIVOT_UNKNOWN: 라벨 배치 좌표 미확정.");
        if (req.Kind != LrfLabelKind.MLEADER && req.Kind != LrfLabelKind.INSERT)
            errors.Add("UNSUPPORTED_LABEL: MLeader/INSERT 라벨만 지원.");
        if (string.IsNullOrWhiteSpace(req.LabelHandle))
            errors.Add("UNSUPPORTED_LABEL: 라벨 occurrence handle 없음.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_GEOMETRY: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (req.GlyphMirror && req.Legibility == LrfLegibility.KEEP_READABLE)
            errors.Add("UNSUPPORTED_LABEL: 가독성 유지(KEEP_READABLE)와 glyph mirror 동시 요청 — 모순(문자 반전은 별도 옵션).");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(anchor·라벨 종류·revision·가독성 정책 확인).");
            return new LrfResult(steps, errors, changes, new LrfPoint(0, 0), 0, "", leader.Count,
                true, true, true, true, true, "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        double ax = anchor?.X ?? 0, ay = anchor?.Y ?? 0, px = place?.X ?? 0, py = place?.Y ?? 0;

        double nx = req.Axis == LrfAxis.VERTICAL_X ? 2 * ax - px : px;
        double ny = req.Axis == LrfAxis.HORIZONTAL_Y ? 2 * ay - py : py;
        double newRot = req.Axis == LrfAxis.VERTICAL_X ? (180.0 - req.RotationDeg + 360.0) % 360.0
                                                       : (360.0 - req.RotationDeg) % 360.0;
        string oldAlign = req.TextAlignment ?? "";
        string newAlign = req.Legibility == LrfLegibility.KEEP_READABLE ? FlipAlign(oldAlign) : oldAlign;

        changes.Add(new LrfChange("Placement", Fmt(px) + "," + Fmt(py), Fmt(nx) + "," + Fmt(ny)));
        changes.Add(new LrfChange("Rotation", Fmt(req.RotationDeg), Fmt(newRot)));
        if (!string.Equals(oldAlign, newAlign, StringComparison.Ordinal))
            changes.Add(new LrfChange("TextAlignment", oldAlign, newAlign));

        double bx = req.Axis == LrfAxis.VERTICAL_X ? 2 * ax - nx : nx;
        double by = req.Axis == LrfAxis.HORIZONTAL_Y ? 2 * ay - ny : ny;
        bool idempotent = Math.Abs(bx - px) < 1e-9 && Math.Abs(by - py) < 1e-9;

        steps.Add($"라벨반전(EDIT·{req.Kind}) · handle '{req.LabelHandle}' · anchor ({Fmt(ax)},{Fmt(ay)}) 고정 · 축 {req.Axis}.");
        steps.Add($"배치 ({Fmt(px)},{Fmt(py)}) → ({Fmt(nx)},{Fmt(ny)}) · 회전 {Fmt(req.RotationDeg)} → {Fmt(newRot)} · 정렬 '{oldAlign}' → '{newAlign}' (가독성 {req.Legibility}).");
        steps.Add($"문자 자체 mirror {(req.GlyphMirror ? "요청(별도 옵션)" : "안 함")} · 리더 route {leader.Count}점 순서 유지(역순 금지) · 물리 geometry 불변.");
        steps.Add("동일 frame 2회 반사 = 원복(레이아웃 정규화 없음) · 제품 실제 동작·명령 등록은 UNKNOWN.");

        var sb = new StringBuilder();
        sb.AppendLine("[C-046 라벨반전 PROVENANCE]");
        sb.AppendLine("placement_mirror_separate_from_glyph_reflection=TRUE");
        sb.AppendLine("anchor_fixed=TRUE");
        sb.AppendLine("double_application_restores_placement=TRUE");
        sb.AppendLine("no_route_reversal=TRUE");
        sb.AppendLine("physical_geometry_unchanged=TRUE");
        sb.AppendLine("reuse=TECH-CAD-003");

        var manifest = "[LABELREFLECT MANIFEST]\nkind=" + req.Kind + "\nhandle=" + req.LabelHandle +
            "\naxis=" + req.Axis + "\nlegibility=" + req.Legibility + "\nglyph_mirror=" + req.GlyphMirror +
            "\nplacement=" + Fmt(nx) + "," + Fmt(ny) + "\nrotation=" + Fmt(newRot) +
            "\nalign=" + newAlign + "\nleader_points=" + leader.Count;

        var receipt = "[C-046 라벨반전 RECEIPT]\nchanges=" + changes.Count +
            "\nwrite_scope=LABEL_AND_EXPLICIT_LEADER_PARTS_ONLY\nanchor_unchanged=TRUE\nleader_order_unchanged=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new LrfResult(steps, errors, changes, new LrfPoint(nx, ny), newRot, newAlign, leader.Count,
            true, true, req.Legibility == LrfLegibility.KEEP_READABLE, !req.GlyphMirror || req.Legibility == LrfLegibility.ALLOW_MIRRORED_TEXT,
            idempotent, manifest, req.ActualRevision, sb.ToString(), receipt);
    }

    private static string FlipAlign(string a)
    {
        var src = a ?? "";
        var s = src.Trim().ToUpperInvariant();
        if (s.EndsWith("LEFT")) return src.Substring(0, src.Length - 4) + "Right";
        if (s.EndsWith("RIGHT")) return src.Substring(0, src.Length - 5) + "Left";
        return src;
    }

    private static string Fmt(double v) => v.ToString("F3", CultureInfo.InvariantCulture);
}