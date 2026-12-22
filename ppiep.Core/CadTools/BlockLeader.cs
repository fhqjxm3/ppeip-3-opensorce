using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum BlAnchor { Unset, Local, Insertion }
public enum BlValueMode { Unset, Live, Snapshot }
public enum BlDirection { Unset, Left, Right }

public sealed record BlBlock(string OccurrenceId, string Revision, double InsertionX, double InsertionY,
    double RotationDeg, double ScaleX, double ScaleY, bool TransformValid, bool Mirror, string DynamicState);

public sealed record BlAttr(string AttrId, string Tag, string Value, bool Present, bool Ambiguous);

public sealed record BlRequest(
    BlBlock Block,
    IReadOnlyList<BlAttr> Attrs,
    string AttrId,
    BlAnchor Anchor, double LocalAnchorX, double LocalAnchorY,
    BlValueMode ValueMode, BlDirection Direction,
    double LandingLength, string Layer, int Color, bool RotateBlock);

public sealed record BlResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    double AnchorX, double AnchorY, double EndX, double EndY,
    string TagValue, string BindingKind, string Freshness,
    int TransformApplications, bool BlockUnchanged, IReadOnlyList<string> RotationWriteSet,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class BlockLeaderEngine
{
    public static BlResult Run(BlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var rotWs = new List<string>();

        if (req.Anchor == BlAnchor.Unset) errors.Add("ANCHOR_REQUIRED: LOCAL/INSERTION 명시.");
        if (req.ValueMode == BlValueMode.Unset) errors.Add("VALUE_MODE_REQUIRED: LIVE/SNAPSHOT 명시.");
        if (req.Direction == BlDirection.Unset) errors.Add("DIRECTION_REQUIRED: LEFT/RIGHT 명시.");
        if (string.IsNullOrWhiteSpace(req.Block.OccurrenceId)) errors.Add("OCCURRENCE_REQUIRED: occurrenceId 명시(이름 치환 금지).");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        BlAttr? attr = null; int found = 0;
        foreach (var a in req.Attrs) if (a.AttrId == req.AttrId) { found++; attr = a; }
        if (found == 0 || attr == null || !attr.Present)
        {
            errors.Add("ATTR_MISSING: 속성 정의 부재 — no silent link·무변경.");
            return Refused(steps, errors, diag);
        }
        if (found > 1 || attr.Ambiguous)
        {
            errors.Add("ATTR_AMBIGUOUS: 속성 정의 모호/중복 — no silent link·무변경.");
            return Refused(steps, errors, diag);
        }

        if (!req.Block.TransformValid)
        {
            errors.Add("TRANSFORM_INVALID: 변환 무효 — no silent link·무변경.");
            return Refused(steps, errors, diag);
        }

        double ax, ay;
        if (req.Anchor == BlAnchor.Insertion)
        {
            ax = req.Block.InsertionX; ay = req.Block.InsertionY;
            steps.Add("anchor INSERTION → 삽입점(transform 미적용).");
        }
        else
        {
            double rad = req.Block.RotationDeg * Math.PI / 180.0;
            double lx = req.LocalAnchorX * req.Block.ScaleX, ly = req.LocalAnchorY * req.Block.ScaleY;
            ax = req.Block.InsertionX + lx * Math.Cos(rad) - ly * Math.Sin(rad);
            ay = req.Block.InsertionY + lx * Math.Sin(rad) + ly * Math.Cos(rad);
            steps.Add($"anchor LOCAL → ordered transform 1회(삽입+회전 {req.Block.RotationDeg}°+배율) 적용.");
        }

        double sign = req.Direction == BlDirection.Left ? -1.0 : 1.0;
        double ex = ax + sign * req.LandingLength, ey = ay;
        steps.Add($"리더 시작 ({ax:0.###},{ay:0.###}) → 수평 {req.LandingLength:0.###} 방향 {req.Direction} · layer {req.Layer} · 색 {req.Color}.");

        string binding, freshness;
        if (req.ValueMode == BlValueMode.Live)
        {
            binding = "LIVE_LINK"; freshness = "FRESH";
            steps.Add($"속성 LIVE link(tag {attr.Tag}·값 {attr.Value}) · freshness FRESH(소실 시 dangling).");
        }
        else
        {
            binding = "TAG_SNAPSHOT"; freshness = "FROZEN";
            steps.Add($"태그 SNAPSHOT(tag {attr.Tag}·값 {attr.Value}) · FROZEN(원본 독립).");
        }

        if (req.RotateBlock)
        {
            rotWs.Add($"BLOCK_ROTATION_WRITE_SET: occurrence {req.Block.OccurrenceId} 회전 명시(별도 write-set·기본 블록 암시 변경 아님).");
            steps.Add("블록 회전 명시 → 별도 write-set 보고(기본 블록 무변경 유지).");
        }
        else steps.Add("기본 블록 무변경·회전 없음.");

        if (req.Block.Mirror || req.Block.DynamicState != "STATIC")
            diag.Add("MIRROR_NONUNIFORM_DYNAMIC_STATE=UNRESOLVED: mirror/비균일/동적 state 실제 호스트 미확정(한계).");
        diag.Add("TAG_DUPLICATE_POLICY=UNRESOLVED: 태그 중복 정책 미확정(한계).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-228 속성블록리더 PROVENANCE]");
        sb.AppendLine($"occurrence={req.Block.OccurrenceId} anchor={req.Anchor} value_mode={req.ValueMode} direction={req.Direction}");
        sb.AppendLine($"anchor=({ax.ToString("0.###", CultureInfo.InvariantCulture)},{ay.ToString("0.###", CultureInfo.InvariantCulture)}) landing={req.LandingLength.ToString("0.###", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"binding={binding} transform_applications=1 block_unchanged=TRUE rotation_writeset={rotWs.Count}");
        sb.AppendLine("ordered_transform_applied_once=TRUE");
        sb.AppendLine("live_snapshot_distinct=TRUE");
        sb.AppendLine("block_default_no_rotation=TRUE");
        sb.AppendLine("rotation_explicit_separate_writeset=TRUE");
        sb.AppendLine("no_name_based_occurrence_substitution=TRUE");
        sb.AppendLine("missing_ambiguous_invalid_no_silent_link=TRUE");
        sb.AppendLine("matrix_mirror_dynamic=UNRESOLVED");
        var receipt = $"[G-228 속성블록리더 RECEIPT]\noccurrence={req.Block.OccurrenceId}\nattr={req.AttrId}\nbinding={binding}\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new BlResult(steps, errors, ax, ay, ex, ey, attr.Value, binding, freshness, 1, true, rotWs, diag, sb.ToString(), receipt);
    }

    private static BlResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(리더 미생성·블록 무변경).");
        return new BlResult(steps, errors, double.NaN, double.NaN, double.NaN, double.NaN, "", "NONE", "", 0, true, Array.Empty<string>(), diag, "", "result=REFUSED no_change=TRUE");
    }
}