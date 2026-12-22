using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum KmOffsetMeaning { Unset, PaperMove, ModelPan }
public enum KmScaleMode { Unset, Fit, Fixed }

public sealed record KmFrame(string Id, double X, double Y, double W, double H, string Label, string Revision);

public sealed record KmRequest(
    IReadOnlyList<KmFrame> Frames,
    double PaperW, double PaperH, string Style, string SheetNoPrefix,
    KmScaleMode ScaleMode, double FixedScale,
    KmOffsetMeaning OffsetMeaning, double OffsetX, double OffsetY);

public sealed record KmSheet(string SheetNo, string FrameId, string LayoutRef, string ViewportRef,
    double Scale, double PaperPosX, double PaperPosY, double ViewCenterX, double ViewCenterY);

public sealed record KmResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<KmSheet> Sheets,
    IReadOnlyList<string> SheetMap,
    bool SourceFramesKept,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class KeyMapEngine
{
    public static KmResult Run(KmRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.OffsetMeaning == KmOffsetMeaning.Unset) errors.Add("OFFSET_MEANING_REQUIRED: PAPER_MOVE/MODEL_PAN 명시(종이 이동·모델 pan 분리).");
        if (req.ScaleMode == KmScaleMode.Unset) errors.Add("SCALE_MODE_REQUIRED: FIT/FIXED 명시.");
        if (req.Frames.Count == 0) errors.Add("EMPTY_FRAMES: 도곽 부재 — 무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var labels = new Dictionary<string, int>();
        foreach (var f in req.Frames)
            labels[f.Label] = labels.TryGetValue(f.Label, out int c) ? c + 1 : 1;
        foreach (var kv in labels)
            if (kv.Value > 1)
            {
                errors.Add($"DUPLICATE_LABEL_AMBIGUOUS: 중복 라벨 '{kv.Key}' 해석 미결 — no silent·무변경.");
                return Refused(steps, errors, diag);
            }

        var sheets = new List<KmSheet>();
        var sheetMap = new List<string>();
        int idx = 0;
        foreach (var f in req.Frames)
        {
            idx++;
            double scale = req.ScaleMode == KmScaleMode.Fit
                ? Math.Min(req.PaperW / f.W, req.PaperH / f.H)
                : req.FixedScale;
            double vcx = f.X + f.W / 2.0, vcy = f.Y + f.H / 2.0;
            double ppx = 0, ppy = 0;
            if (req.OffsetMeaning == KmOffsetMeaning.PaperMove)
            {
                ppx = req.OffsetX; ppy = req.OffsetY;
            }
            else
            {
                vcx += req.OffsetX; vcy += req.OffsetY;
            }
            string sheetNo = $"{req.SheetNoPrefix}{idx:D2}";
            string layoutRef = $"LYT_{f.Id}";
            string viewportRef = $"VPT_{f.Id}";
            sheets.Add(new KmSheet(sheetNo, f.Id, layoutRef, viewportRef, scale, ppx, ppy, vcx, vcy));
            sheetMap.Add($"{f.Id}→{sheetNo}");
            steps.Add($"도곽 {f.Id}({f.Label}) → {sheetNo} layout {layoutRef}/viewport {viewportRef} · scale {scale:0.####} · {req.OffsetMeaning} offset({req.OffsetX:0.###},{req.OffsetY:0.###}).");
        }
        steps.Add($"키맵 sheet map [{string.Join(", ", sheetMap)}] · 원본 도곽 {req.Frames.Count}개 보존.");
        diag.Add("HOST_LAYOUT_API=UNRESOLVED: 실 호스트 layout/viewport 생성 API 미확정(계획 보고·실호출 검증 필요).");
        diag.Add("DUPLICATE_LABEL_INTERPRETATION=UNRESOLVED: 중복 원문 라벨 해석 미결(거절 처리).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-232 KeyMapLayout PROVENANCE]");
        sb.AppendLine($"frames={req.Frames.Count} sheets={sheets.Count} paper={req.PaperW.ToString("0.###", CultureInfo.InvariantCulture)}x{req.PaperH.ToString("0.###", CultureInfo.InvariantCulture)} style={req.Style}");
        sb.AppendLine($"scale_mode={req.ScaleMode} offset_meaning={req.OffsetMeaning}");
        sb.AppendLine("paper_move_model_pan_separate=TRUE");
        sb.AppendLine("paper_model_units_separate=TRUE");
        sb.AppendLine("source_frames_kept=TRUE");
        sb.AppendLine("explicit_sheet_plan=TRUE");
        sb.AppendLine("duplicate_label_ambiguous_rejected=TRUE");
        sb.AppendLine("reuse=LC310606-LAYOUT,TECH-GEO-002,TECH-HOST-001,TECH-UNIT-001");
        sb.AppendLine("host_layout_api=UNRESOLVED");
        var receipt = $"[G-232 KeyMapLayout RECEIPT]\nsheets={sheets.Count}\nsource_frames_kept=TRUE\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new KmResult(steps, errors, sheets, sheetMap, true, diag, sb.ToString(), receipt);
    }

    private static KmResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(layout 미생성·도곽 보존).");
        return new KmResult(steps, errors, Array.Empty<KmSheet>(), Array.Empty<string>(), true, diag, "", "result=REFUSED no_change=TRUE");
    }
}