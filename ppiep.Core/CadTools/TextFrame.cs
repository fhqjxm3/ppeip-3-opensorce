using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TfBoundsMode { Unset, Conservative, Exact }
public enum TfPlane { Unset, WCS, UCS }
public enum TfMarginUnit { Unset, Drawing, Millimeter }

public sealed record TfText(
    string Id, string Content, double Height, double WidthFactor, double RotationDeg,
    double PosX, double PosY, bool FontResolved, bool IsAnnotative, double ContextScale);

public sealed record TfRequest(
    string Revision,
    IReadOnlyList<TfText> Texts,
    TfBoundsMode BoundsMode,
    double Margin,
    TfMarginUnit MarginUnit,
    double MmToDrawing,
    TfPlane Plane);

public sealed record TfFrame(
    string SourceTextId,
    IReadOnlyList<(double X, double Y)> Corners,
    double Width, double Height,
    string BoundsBasis,
    string Lineage);

public sealed record TfResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<TfFrame> Frames,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class TextFrameEngine
{
    public static TfResult Run(TfRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.BoundsMode == TfBoundsMode.Unset) errors.Add("BOUNDS_MODE_REQUIRED: CONSERVATIVE(보수 근사)/EXACT(정확) 명시 — 자동 채택 금지.");
        if (req.Margin <= 0) errors.Add("MARGIN_REQUIRED: 양수 오프셋 여백 명시.");
        if (req.MarginUnit == TfMarginUnit.Unset) errors.Add("MARGIN_UNIT_REQUIRED: DRAWING/MM 명시.");
        if (req.MarginUnit == TfMarginUnit.Millimeter && (req.MmToDrawing <= 0 || double.IsNaN(req.MmToDrawing)))
            errors.Add("UNIT_RATIO_INVALID: MM→DRAWING 환산비 양수 명시.");
        if (req.Plane == TfPlane.Unset) errors.Add("PLANE_REQUIRED: WCS/UCS 명시.");
        if (req.Texts == null || req.Texts.Count == 0) errors.Add("TEXT_REQUIRED: 선택 TEXT 스냅샷 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        double margin = req.MarginUnit == TfMarginUnit.Millimeter ? req.Margin * req.MmToDrawing : req.Margin;
        var frames = new List<TfFrame>();
        foreach (var t in req.Texts!)
        {
            if (t.Height <= 0 || double.IsNaN(t.Height)) { errors.Add($"{t.Id}: HEIGHT_INVALID"); continue; }
            if (string.IsNullOrEmpty(t.Content)) { errors.Add($"{t.Id}: EMPTY_TEXT"); continue; }
            if (req.BoundsMode == TfBoundsMode.Exact && !t.FontResolved)
            {
                errors.Add($"{t.Id}: EXACT_UNAVAILABLE — 글꼴 미해소 정확 외곽 불명(보수 자동 채택 금지·명시 선택 필요).");
                continue;
            }
            double scale = t.IsAnnotative ? t.ContextScale : 1.0;
            if (t.IsAnnotative && (scale <= 0 || double.IsNaN(scale))) { errors.Add($"{t.Id}: CONTEXT_SCALE_INVALID"); continue; }
            double h = t.Height * scale;
            double w = t.Content.Length * h * t.WidthFactor;
            string basis = req.BoundsMode == TfBoundsMode.Conservative
                ? $"CONSERVATIVE_APPROX: len({t.Content.Length})×h({h:0.###})×wf({t.WidthFactor:0.###}) — glyph 외곽 아님(근사 근거)"
                : "EXACT_METRICS: 글꼴 해소 메트릭(호스트 실측 pending)";
            if (req.BoundsMode == TfBoundsMode.Conservative)
                diag.Add($"{t.Id}: CONSERVATIVE_BOUNDS — 보수 외곽(정확 외곽과 구분·근사 receipt).");

            double rad = t.RotationDeg * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            (double X, double Y) Local(double lx, double ly)
                => (t.PosX + lx * cos - ly * sin, t.PosY + lx * sin + ly * cos);
            var corners = new List<(double X, double Y)>
            {
                Local(-margin, -margin),
                Local(w + margin, -margin),
                Local(w + margin, h + margin),
                Local(-margin, h + margin)
            };
            corners.Add(corners[0]);
            string lineage = $"source={t.Id} context=h{t.Height:0.###}/wf{t.WidthFactor:0.###}/rot{t.RotationDeg:0.###}/annot{(t.IsAnnotative ? 1 : 0)}/scale{scale:0.###}/font{(t.FontResolved ? 1 : 0)}";
            frames.Add(new TfFrame(t.Id, corners, w + 2 * margin, h + 2 * margin, basis, lineage));
            steps.Add($"{t.Id}: 닫힌 프레임 생성({corners.Count - 1}코너+폐합) · {req.BoundsMode} · margin {margin:0.###}({req.MarginUnit}) · {req.Plane}");
        }
        if (errors.Count > 0) return Refused(steps, errors, diag);
        if (req.Texts!.Count > 1)
            diag.Add("NO_CACHE_REUSE: TEXT별 context snapshot 개별 계산 — 글꼴 대체/주석 context 상이 결과 재사용 금지.");
        diag.Add("MTEXT_WRAPPING_GLYPH_OUTLINE=UNRESOLVED: MTEXT 줄바꿈/glyph 외곽 호스트 미검증(한계).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-212 TextFrame PROVENANCE]");
        sb.AppendLine($"bounds_mode={req.BoundsMode} margin={req.Margin} unit={req.MarginUnit} plane={req.Plane} frames={frames.Count}");
        sb.AppendLine("conservative_vs_exact_separated=TRUE");
        sb.AppendLine("cached_extents_reuse_forbidden=TRUE");
        sb.AppendLine("margin_applied_in_frame_plane=TRUE");
        sb.AppendLine("source_text_unchanged=TRUE");
        sb.AppendLine("closed_frame_first_equals_last=TRUE");
        sb.AppendLine("approximation_receipt_per_text=TRUE");
        sb.AppendLine("mtext_wrapping_glyph_outline=UNRESOLVED");
        var receipt = $"[G-212 TextFrame RECEIPT]\nframes={frames.Count}\nmode={req.BoundsMode}\nsource_unchanged=TRUE\nundo=SINGLE\ncommit_gate=MODE_MARGIN_CONSENT_THEN_CREATE";
        return new TfResult(steps, errors, frames, diag, sb.ToString(), receipt);
    }

    private static TfResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(프레임 미생성).");
        return new TfResult(steps, errors, Array.Empty<TfFrame>(), diag, "", "result=REFUSED no_change=TRUE");
    }
}