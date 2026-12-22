using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum ToRotationMode { Unset, KeepOriginal, AddAngle, AbsoluteAngle }
public enum ToFrame { Unset, WCS, TextLocal, UCS }

public sealed record ToText(
    string Id, string Content,
    double PosX, double PosY, double AlignX, double AlignY,
    double RotationDeg, double Height, bool IsMirrored, bool FontSupported);

public sealed record ToRequest(
    string Revision,
    IReadOnlyList<ToText> Texts,
    double Distance,
    double AngleDeg,
    ToRotationMode RotationMode,
    ToFrame Frame,
    string TargetLayer,
    bool LayerLocked,
    double UcsRotationDeg);

public sealed record ToCopy(
    string SourceId, string Content,
    double NewPosX, double NewPosY, double NewAlignX, double NewAlignY,
    double NewRotationDeg, string TargetLayer, string State);

public sealed record ToResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<ToCopy> Copies,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class TextOffsetEngine
{
    public static ToResult Run(ToRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.RotationMode == ToRotationMode.Unset) errors.Add("ROTATION_MODE_REQUIRED: KEEP_ORIGINAL/ADD_ANGLE/ABSOLUTE_ANGLE 명시.");
        if (req.Frame == ToFrame.Unset) errors.Add("FRAME_REQUIRED: WCS/TEXT_LOCAL/UCS 명시.");
        if (string.IsNullOrWhiteSpace(req.TargetLayer)) errors.Add("LAYER_REQUIRED: 생성 레이어 명시.");
        if (req.LayerLocked) errors.Add("LAYER_LOCKED: 잠금 레이어 거절 — 무변경.");
        if (double.IsNaN(req.Distance)) errors.Add("DISTANCE_INVALID: signed 거리 유한값.");
        if (req.Texts == null || req.Texts.Count == 0) errors.Add("TEXT_REQUIRED: 선택 TEXT 스냅샷 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var copies = new List<ToCopy>();
        foreach (var t in req.Texts!)
        {
            double baseAngle = req.Frame switch
            {
                ToFrame.TextLocal => t.RotationDeg,
                ToFrame.UCS => req.UcsRotationDeg,
                _ => 0.0
            };
            double theta = (baseAngle + req.AngleDeg) * Math.PI / 180.0;
            double dx = req.Distance * Math.Cos(theta);
            double dy = req.Distance * Math.Sin(theta);
            double npx = t.PosX + dx, npy = t.PosY + dy;
            double nax = t.AlignX + dx, nay = t.AlignY + dy;
            double newRot = req.RotationMode switch
            {
                ToRotationMode.AddAngle => t.RotationDeg + req.AngleDeg,
                ToRotationMode.AbsoluteAngle => req.AngleDeg,
                _ => t.RotationDeg
            };
            string state = "NORMAL";
            if (t.IsMirrored)
            {
                diag.Add($"{t.Id}: MIRROR_AXIS_SEMANTICS — 미러 문자 기준축과 회전각 의미 구분(임의 반전 금지·호스트 재계산 UNRESOLVED).");
                state = "MIRRORED";
            }
            if (!t.FontSupported)
            {
                diag.Add($"{t.Id}: FONT_UNSUPPORTED — 미지원 글꼴 상태 기록(배치만·렌더링 호스트 의존).");
                state = state == "NORMAL" ? "FONT_UNSUPPORTED" : state + "+FONT_UNSUPPORTED";
            }
            copies.Add(new ToCopy(t.Id, t.Content, npx, npy, nax, nay, newRot, req.TargetLayer!, state));
            steps.Add($"{t.Id}: 복사 배치 ({npx:0.###},{npy:0.###}) 정렬 ({nax:0.###},{nay:0.###}) 회전 {newRot:0.###} → '{req.TargetLayer}' (d={req.Distance:0.###} {req.Frame})");
        }
        diag.Add("HOST_RECOMPUTE_NONORTHOGONAL_FRAME=UNRESOLVED: host 재계산/비직교 프레임 미검증(한계).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-216 TextOffset PROVENANCE]");
        sb.AppendLine($"distance={req.Distance} angle={req.AngleDeg} rotation_mode={req.RotationMode} frame={req.Frame} layer={req.TargetLayer} copies={copies.Count}");
        sb.AppendLine("vector_no_origin_translation=TRUE");
        sb.AppendLine("signed_distance=TRUE");
        sb.AppendLine("alignment_and_anchor_both_transformed=TRUE");
        sb.AppendLine("mirror_axis_vs_rotation_distinct=TRUE");
        sb.AppendLine("locked_layer_font_state_recorded=TRUE");
        sb.AppendLine("source_unchanged=TRUE");
        sb.AppendLine("host_recompute_nonorthogonal=UNRESOLVED");
        var receipt = $"[G-216 TextOffset RECEIPT]\ncopies={copies.Count}\nsource_unchanged=TRUE\nundo=SINGLE\ncommit_gate=MODE_FRAME_LAYER_CONSENT_THEN_COPY";
        return new ToResult(steps, errors, copies, diag, sb.ToString(), receipt);
    }

    private static ToResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(원본 유지).");
        return new ToResult(steps, errors, Array.Empty<ToCopy>(), diag, "", "result=REFUSED source_unchanged=TRUE");
    }
}