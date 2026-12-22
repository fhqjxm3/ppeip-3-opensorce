using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum QtPlane { Unset, Model, Paper }
public enum QtHeightMode { Unset, ModelFixed, PaperScaled, Annotative }
public enum QtAlignment { Unset, Left, Center, Right }

public sealed record QtFontCandidate(string Name, IReadOnlyList<char> SupportedGlyphs);

public sealed record QtRequest(
    string Revision,
    string Text,
    (double X, double Y) Anchor,
    QtPlane Plane,
    QtHeightMode HeightMode,
    double ModelFixedHeight,
    double PaperHeight,
    double Ratio,
    double MmPerModelUnit,
    IReadOnlyList<QtFontCandidate> FontCandidates,
    bool Bold,
    bool Italic,
    bool Rotation90,
    QtAlignment Alignment,
    IReadOnlyList<double> AnnotationScales,
    double ViewportScale,
    string SharedStyleName);

public sealed record QtPlan(
    string Text,
    (double X, double Y) Position,
    double Height,
    double Rotation,
    string Alignment,
    string FontResolved,
    bool FallbackUsed,
    bool Bold,
    bool Italic,
    bool Rotation90,
    string Plane,
    string HeightMode,
    string StyleAction);

public sealed record QtContextRecord(string Kind, double Scale, string Note);

public sealed record QtResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    QtPlan? Plan,
    IReadOnlyList<QtContextRecord> ContextRecords,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class QuickTextEngine
{
    public static QtResult Run(QtRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var ctx = new List<QtContextRecord>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.Plane == QtPlane.Unset) errors.Add("PLANE_REQUIRED: model/paper 명시.");
        if (req.HeightMode == QtHeightMode.Unset) errors.Add("HEIGHT_MODE_REQUIRED: model_fixed/paper_scaled/annotative 명시.");
        if (req.Alignment == QtAlignment.Unset) errors.Add("ALIGNMENT_REQUIRED: left/center/right 명시.");
        if (req.FontCandidates == null || req.FontCandidates.Count == 0) errors.Add("FONT_REQUIRED: 글꼴 후보 명시(무음 대체 금지).");
        if (req.Text == null) errors.Add("TEXT_REQUIRED: 문자 원형 필수.");
        else if (req.Text.Length == 0) errors.Add("EMPTY_TEXT: 빈 문자열 — glyph 부족과 구분되는 별도 상태.");
        if (req.HeightMode == QtHeightMode.PaperScaled)
        {
            if (double.IsNaN(req.Ratio) || double.IsInfinity(req.Ratio) || req.Ratio <= 0) errors.Add("RATIO_INVALID: model:paper 비 양의 유한값 필수.");
            if (double.IsNaN(req.MmPerModelUnit) || double.IsInfinity(req.MmPerModelUnit) || req.MmPerModelUnit < 0) errors.Add("UNIT_INVALID: 단위당 mm 양의 유한값 필수.");
            else if (req.MmPerModelUnit == 0) errors.Add("UNKNOWN_UNIT: 단위 추측 금지 — mm/단위 명시 필수.");
            if (req.PaperHeight <= 0) errors.Add("PAPER_HEIGHT_INVALID: 종이 높이 > 0.");
        }
        if (req.HeightMode == QtHeightMode.ModelFixed && req.ModelFixedHeight <= 0) errors.Add("FIXED_HEIGHT_INVALID: 고정 높이 > 0.");
        if (req.HeightMode == QtHeightMode.Annotative)
        {
            if (req.PaperHeight <= 0) errors.Add("PAPER_HEIGHT_INVALID: 주석 종이 높이 > 0.");
            if (req.AnnotationScales == null || req.AnnotationScales.Count == 0) errors.Add("ANNOTATIVE_CONTEXT_REQUIRED: 주석 축척 context 명시.");
        }
        if (errors.Count > 0) return Refused(steps, errors, diag, ctx);

        double height;
        string modeNote;
        if (req.HeightMode == QtHeightMode.ModelFixed) { height = req.ModelFixedHeight; modeNote = "model_fixed(명시 높이)"; }
        else if (req.HeightMode == QtHeightMode.Annotative)
        {
            height = req.PaperHeight;
            modeNote = "annotative(paper 높이 그대로·호스트 context 적용·재곱 금지)";
            foreach (var s in req.AnnotationScales!)
                ctx.Add(new QtContextRecord("annotation_scale", s, "주석 축척 적용 이력(별도)"));
            if (req.ViewportScale > 0)
                ctx.Add(new QtContextRecord("viewport_scale", req.ViewportScale, "뷰포트 축척 적용 이력(별도·주석과 분리)"));
        }
        else if (req.Plane == QtPlane.Paper) { height = req.PaperHeight; modeNote = "paper 평면(종이 높이 그대로)"; }
        else { height = req.PaperHeight * req.Ratio / req.MmPerModelUnit; modeNote = $"paper_scaled h_model=h*r/u={req.PaperHeight}*{req.Ratio}/{req.MmPerModelUnit}"; }

        var chars = req.Text!.Distinct().ToArray();
        string resolved = "";
        bool fallback = false;
        var primary = req.FontCandidates![0];
        var missingPrimary = chars.Where(c => !primary.SupportedGlyphs.Contains(c)).ToList();
        if (missingPrimary.Count == 0) resolved = primary.Name;
        else
        {
            diag.Add($"GLYPH_MISSING: 기본 '{primary.Name}' 부족 [{new string(missingPrimary.ToArray())}] — 빈 문자열과 구분.");
            QtFontCandidate? fb = null;
            foreach (var cand in req.FontCandidates.Skip(1))
                if (chars.All(c => cand.SupportedGlyphs.Contains(c))) { fb = cand; break; }
            if (fb == null) { errors.Add("GLYPH_UNRESOLVED: 명시 후보 중 전체 커버 불가 — 무음 대체 금지·거절."); return Refused(steps, errors, diag, ctx); }
            resolved = fb.Name;
            fallback = true;
            diag.Add($"GLYPH_FALLBACK_EXPLICIT: '{fb.Name}' 명시 대체(원본 스타일 '{req.SharedStyleName}' 유지).");
        }

        double rotation = req.Rotation90 ? Math.PI / 2 : 0;
        var plan = new QtPlan(req.Text!, req.Anchor, height, rotation, req.Alignment.ToString(), resolved, fallback,
            req.Bold, req.Italic, req.Rotation90, req.Plane.ToString(), req.HeightMode.ToString(),
            fallback ? "SHARED_STYLE_PRESERVED_FONT_OVERRIDE" : "SHARED_STYLE_AS_IS");
        steps.Add($"문자 생성 계획: '{req.Text}' 높이 {height:0.######}({modeNote}) · 글꼴 {resolved}{(fallback ? "(명시 대체)" : "")} · 회전 {rotation:0.###} · 정렬 {req.Alignment}");

        var sb = new StringBuilder();
        sb.AppendLine("[G-209 QuickText PROVENANCE]");
        sb.AppendLine($"plane={req.Plane} height_mode={req.HeightMode} height={height:0.######} font={resolved} fallback={fallback}");
        sb.AppendLine("h_model=h_paper*r/u_nonannotative_only=TRUE");
        sb.AppendLine("annotative_no_remultiply=TRUE");
        sb.AppendLine("ratio_unit_positive_finite_checked=TRUE");
        sb.AppendLine("missing_glyph_distinct_from_empty_string=TRUE");
        sb.AppendLine("no_silent_fallback_substitution=TRUE");
        sb.AppendLine("shared_style_unchanged=TRUE");
        sb.AppendLine("rotation90_alignment_preserved_separately=TRUE");
        sb.AppendLine("annotation_viewport_history_separated=TRUE");
        sb.AppendLine("unit_guess_forbidden=TRUE");
        sb.AppendLine("fixed_height_style_override_host=UNKNOWN");
        sb.AppendLine("shx_bigfont_version_fallback=UNRESOLVED");
        var receipt = $"[G-209 QuickText RECEIPT]\nplan=1\nheight={height:0.######}\nshared_style_changes=0\ncontext_records={ctx.Count}\nundo=SINGLE\ncommit_gate=MODE_CONSENT_THEN_CREATE";
        return new QtResult(steps, errors, plan, ctx, diag, sb.ToString(), receipt);
    }

    private static QtResult Refused(List<string> steps, List<string> errors, List<string> diag, List<QtContextRecord> ctx)
    {
        steps.Add("거절: 게이트 미충족 — 생성 없음·공유 스타일 불변.");
        return new QtResult(steps, errors, null, ctx, diag, "", "result=REFUSED no_create=TRUE shared_style_unchanged=TRUE");
    }
}