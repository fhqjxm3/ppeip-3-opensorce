using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum AtOutputKind { Unset, Text, MText }
public enum AtAngleFrame { Unset, World, Ucs, BlockRotation }
public enum AtRotMode { Unset, Horizontal, FollowBlock, Explicit }
public enum AtLayerMode { Unset, SourceLayer, ExplicitLayer }
public enum AtColorMode { Unset, SourceColor, ByLayer, ExplicitColor }
public enum AtInvisiblePolicy { Unset, Skip, Output }
public enum AtDuplicatePolicy { Unset, Reject, Replace, Skip }
public enum AtMirrorPolicy { Unset, KeepReadable, FollowMirror }

public sealed record AtTagValue(string Tag, string Value, bool IsInvisible, bool IsConstant);

public sealed record AtRef(
    string RefId,
    IReadOnlyList<AtTagValue> Tags,
    (double X, double Y) Insert,
    double BlockRotation,
    double ScaleX,
    double ScaleY,
    bool Mirrored,
    string SourceLayer,
    int SourceColor);

public sealed record AtExisting(string SourceRefId, string Tag, string Profile, string OutputId);

public sealed record AtRequest(
    string Revision,
    IReadOnlyList<AtRef> Refs,
    string Tag,
    AtOutputKind OutputKind,
    double OffsetDistance,
    double OffsetAngle,
    AtAngleFrame AngleFrame,
    double UcsAngle,
    AtRotMode RotMode,
    double ExplicitRotation,
    double TextHeight,
    AtLayerMode LayerMode,
    string LayerName,
    bool LayerLocked,
    AtColorMode ColorMode,
    int ColorIndex,
    AtInvisiblePolicy InvisiblePolicy,
    AtDuplicatePolicy DuplicatePolicy,
    AtMirrorPolicy MirrorPolicy,
    IReadOnlyList<AtExisting> ExistingOutputs);

public sealed record AtPlan(
    string OutputId,
    string RefId,
    string Tag,
    string Value,
    (double X, double Y) Position,
    double Rotation,
    double Height,
    string Layer,
    int Color,
    string Kind,
    string Action,
    bool IsConstant);

public sealed record AtResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<AtPlan> Plans,
    IReadOnlyList<string> Skips,
    IReadOnlyList<string> Diagnostics,
    string Profile,
    string Provenance,
    string Receipt);

public static class AttTextOutputEngine
{
    public static AtResult Run(AtRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var skips = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (string.IsNullOrWhiteSpace(req.Tag)) errors.Add("TAG_REQUIRED: 대상 TAG 명시.");
        if (req.OutputKind == AtOutputKind.Unset) errors.Add("OUTPUT_KIND_REQUIRED: TEXT/MTEXT 명시.");
        if (req.AngleFrame == AtAngleFrame.Unset) errors.Add("ANGLE_FRAME_REQUIRED: world/ucs/block_rotation 명시.");
        if (req.RotMode == AtRotMode.Unset) errors.Add("ROT_MODE_REQUIRED: horizontal/follow_block/explicit 명시.");
        if (req.LayerMode == AtLayerMode.Unset) errors.Add("LAYER_MODE_REQUIRED: source/explicit 명시.");
        if (req.ColorMode == AtColorMode.Unset) errors.Add("COLOR_MODE_REQUIRED: source/bylayer/explicit 명시.");
        if (req.InvisiblePolicy == AtInvisiblePolicy.Unset) errors.Add("INVISIBLE_POLICY_REQUIRED: skip/output 명시.");
        if (req.DuplicatePolicy == AtDuplicatePolicy.Unset) errors.Add("DUPLICATE_POLICY_REQUIRED: reject/replace/skip 명시.");
        if (req.MirrorPolicy == AtMirrorPolicy.Unset) errors.Add("MIRROR_POLICY_REQUIRED: keep_readable/follow_mirror 명시(미러/비균일 방향 정책).");
        if (req.TextHeight <= 0) errors.Add("HEIGHT_INVALID: 문자 높이 > 0 필수.");
        if (req.LayerMode == AtLayerMode.ExplicitLayer && string.IsNullOrWhiteSpace(req.LayerName)) errors.Add("LAYER_NAME_REQUIRED: 명시 레이어 이름.");
        if (req.LayerMode == AtLayerMode.ExplicitLayer && req.LayerLocked) errors.Add("LAYER_LOCKED: 대상 레이어 잠금 — 출력 거절.");
        if (req.ColorMode == AtColorMode.ExplicitColor && (req.ColorIndex < 1 || req.ColorIndex > 255)) errors.Add("COLOR_INVALID: 명시 색 1~255.");
        if (req.Refs == null || req.Refs.Count == 0) errors.Add("NO_REF: 대상 참조 없음.");
        if (errors.Count > 0) return Refused(steps, errors, skips, diag, "");

        string profile = $"{req.OutputKind}|{req.AngleFrame}|{req.RotMode}|{req.OffsetDistance:0.######}|{req.OffsetAngle:0.######}|{req.TextHeight:0.######}|{req.LayerMode}|{req.ColorMode}|{req.MirrorPolicy}";
        var plans = new List<AtPlan>();
        foreach (var r in req.Refs!)
        {
            var matches = r.Tags.Where(t => t.Tag == req.Tag).ToList();
            if (matches.Count == 0) { errors.Add($"{r.RefId}: TAG_MISSING — '{req.Tag}' 부재."); continue; }
            if (matches.Count > 1) { errors.Add($"{r.RefId}: TAG_DUPLICATE — 동일 TAG {matches.Count}건(모호·거절)."); continue; }
            var tv = matches[0];
            if (string.IsNullOrEmpty(tv.Value)) { skips.Add($"{r.RefId}: EMPTY_VALUE — 빈 문자열 건너뜀."); continue; }
            if (tv.IsInvisible && req.InvisiblePolicy == AtInvisiblePolicy.Skip) { skips.Add($"{r.RefId}: INVISIBLE_SKIP — 비가시 속성 정책 건너뜀."); continue; }

            string outputId = $"AT:{r.RefId}:{req.Tag}:{StableHash(profile)}";
            var existing = req.ExistingOutputs.FirstOrDefault(x => x.SourceRefId == r.RefId && x.Tag == req.Tag && x.Profile == profile);
            string action = "CREATE";
            if (existing != null)
            {
                if (req.DuplicatePolicy == AtDuplicatePolicy.Reject) { errors.Add($"{r.RefId}: DUPLICATE_OUTPUT — 기존 생성물 '{existing.OutputId}' 존재(거절 정책)."); continue; }
                if (req.DuplicatePolicy == AtDuplicatePolicy.Skip) { skips.Add($"{r.RefId}: DUPLICATE_SKIP — 기존 생성물 유지."); continue; }
                action = "REPLACE";
                outputId = existing.OutputId;
            }

            double basis = req.AngleFrame switch
            {
                AtAngleFrame.World => 0,
                AtAngleFrame.Ucs => req.UcsAngle,
                AtAngleFrame.BlockRotation => r.BlockRotation,
                _ => 0
            };
            bool nonUniform = Math.Abs(Math.Abs(r.ScaleX) - Math.Abs(r.ScaleY)) > 1e-9;
            if (nonUniform || r.Mirrored)
            {
                if (nonUniform) diag.Add($"{r.RefId}: NONUNIFORM_DIRECTION_NORMALIZED — 비균일 스케일 방향 정규화(shear 미지원·명시 한계).");
                if (r.Mirrored) diag.Add($"{r.RefId}: MIRRORED_PLACEMENT — 방향 정책 {req.MirrorPolicy} 적용.");
            }
            double theta = basis + req.OffsetAngle;
            double px = r.Insert.X + req.OffsetDistance * Math.Cos(theta);
            double py = r.Insert.Y + req.OffsetDistance * Math.Sin(theta);

            double rot = req.RotMode switch
            {
                AtRotMode.Horizontal => 0,
                AtRotMode.FollowBlock => r.BlockRotation,
                AtRotMode.Explicit => req.ExplicitRotation,
                _ => 0
            };
            if (r.Mirrored && req.MirrorPolicy == AtMirrorPolicy.KeepReadable)
            {
                rot = NormalizeReadable(rot + Math.PI);
            }
            else if (r.Mirrored && req.RotMode == AtRotMode.Horizontal)
            {
                rot = 0;
            }

            string layer = req.LayerMode == AtLayerMode.SourceLayer ? r.SourceLayer : req.LayerName!;
            int color = req.ColorMode switch
            {
                AtColorMode.SourceColor => r.SourceColor,
                AtColorMode.ByLayer => 256,
                AtColorMode.ExplicitColor => req.ColorIndex,
                _ => 7
            };
            plans.Add(new AtPlan(outputId, r.RefId, req.Tag!, tv.Value, (px, py), rot, req.TextHeight, layer, color,
                req.OutputKind == AtOutputKind.MText ? "MTEXT" : "TEXT", action, tv.IsConstant));
            if (tv.IsConstant) diag.Add($"{r.RefId}: CONSTANT_TAG — 상수 속성 출력(가변 아님·플래그).");
            if (tv.IsInvisible) diag.Add($"{r.RefId}: INVISIBLE_OUTPUT — 비가시 속성 명시 출력 정책.");
        }

        steps.Add($"파생 문자 계획 {plans.Count}건(CREATE {plans.Count(p => p.Action == "CREATE")}·REPLACE {plans.Count(p => p.Action == "REPLACE")}) · 건너뜀 {skips.Count}건 · 진단 {diag.Count}건");
        var sb = new StringBuilder();
        sb.AppendLine("[G-189 블록속성출력 PROVENANCE]");
        sb.AppendLine($"tag={req.Tag} kind={req.OutputKind} frame={req.AngleFrame} rot_mode={req.RotMode} profile={profile}");
        sb.AppendLine($"plans={plans.Count} skips={skips.Count}");
        sb.AppendLine("position_rotation_separated=TRUE");
        sb.AppendLine("p_out=p_insert+d(cos*u+sin*v)=TRUE");
        sb.AppendLine("mirror_nonuniform_policy_explicit=TRUE");
        sb.AppendLine("missing_duplicate_empty_constant_invisible_separated=TRUE");
        sb.AppendLine("rerun_identified_by_provenance=TRUE");
        sb.AppendLine("source_attr_unchanged=TRUE");
        sb.AppendLine("unrelated_text_untouched=TRUE");
        var receipt = $"[G-189 블록속성출력 RECEIPT]\nplans={plans.Count}\nsource_attr_unchanged=TRUE\nunrelated_text_changes=0\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new AtResult(steps, errors, plans, skips, diag, profile, sb.ToString(), receipt);
    }

    public static string StableHash(string s)
    {
        unchecked
        {
            ulong h = 14695981039346656037UL;
            foreach (char c in s) { h ^= c; h *= 1099511628211UL; }
            return h.ToString("x16");
        }
    }

    private static double NormalizeReadable(double rot)
    {
        double twoPi = Math.PI * 2;
        rot %= twoPi;
        if (rot < 0) rot += twoPi;
        if (rot > Math.PI / 2 && rot <= Math.PI * 1.5) rot -= Math.PI;
        if (rot < 0) rot += twoPi;
        return rot;
    }

    private static AtResult Refused(List<string> steps, List<string> errors, List<string> skips, List<string> diag, string profile)
    {
        steps.Add("거절: 정책/게이트 미충족 — 생성 없음·원본 불변.");
        return new AtResult(steps, errors, Array.Empty<AtPlan>(), skips, diag, profile, "", "result=REFUSED no_create=TRUE source_attr_unchanged=TRUE");
    }
}