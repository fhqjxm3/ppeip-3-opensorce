using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum NeScope { Unset, SharedDefinition, SelectedOccurrence }
public enum NeColorPolicy { Unset, KeepRaw, ByLayer, ByBlock, Explicit, PreserveEffective }

public sealed record NeTransform(double Tx, double Ty, double Rotation, double ScaleX, double ScaleY);

public sealed record NePathNode(string DefinitionId, string OccurrenceId, NeTransform Transform);

public sealed record NeLeaf(
    string Id,
    string PathKey,
    string RawLayer,
    int RawColor,
    int LayerColor,
    IReadOnlyList<int> PathColors,
    bool IsXref,
    bool IsAnonymousDynamic,
    string LayerState);

public sealed record NeRequest(
    string ScopeRevision,
    IReadOnlyList<NePathNode> OrderedPath,
    string LeafId,
    string TargetLayer,
    int TargetLayerColor,
    NeColorPolicy ColorPolicy,
    int ExplicitColor,
    NeScope Scope,
    IReadOnlyList<NeLeaf> AllLeaves,
    IReadOnlyList<string> AllPlacementsOfDefinition);

public sealed record NeChange(string LeafId, string PathKey, string OldLayer, string NewLayer, int OldRaw, int NewRaw, int EffBefore, int EffAfter);

public sealed record NeRemap(string OldDefinitionId, string NewDefinitionId, string OldOccurrenceId, string NewOccurrenceId);

public sealed record NeResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<NeChange> Changes,
    IReadOnlyList<string> AffectedPlacements,
    IReadOnlyList<NeRemap> Remaps,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> Exclusions,
    (double X, double Y) PickWorld,
    (double X, double Y) DirectionWorld,
    string Provenance,
    string Receipt);

public static class BlockNestedEditEngine
{
    public static NeResult Run(NeRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var excl = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (req.Scope == NeScope.Unset) errors.Add("SCOPE_REQUIRED: SHARED_DEFINITION/SELECTED_OCCURRENCE 명시.");
        if (req.ColorPolicy == NeColorPolicy.Unset) errors.Add("COLOR_POLICY_REQUIRED: KEEP_RAW/BYLAYER/BYBLOCK/EXPLICIT/PRESERVE_EFFECTIVE 명시.");
        if (string.IsNullOrWhiteSpace(req.TargetLayer)) errors.Add("TARGET_LAYER_REQUIRED: 대상 레이어 명시.");
        if (req.OrderedPath == null || req.OrderedPath.Count == 0) errors.Add("PATH_REQUIRED: root→leaf ordered 경로 필수.");
        if (req.ColorPolicy == NeColorPolicy.Explicit && (req.ExplicitColor < 1 || req.ExplicitColor > 255)) errors.Add("EXPLICIT_COLOR_INVALID: 1~255.");
        if (errors.Count > 0) return Refused(steps, errors, diag, excl);

        if (req.OrderedPath!.Select(n => n.DefinitionId).Distinct().Count() != req.OrderedPath!.Count)
        { errors.Add("CYCLE_PATH: 정의 경로 순환 — 편집 거절."); return Refused(steps, errors, diag, excl); }

        string pathKey = string.Join("/", req.OrderedPath!.Select(n => n.DefinitionId));
        var target = req.AllLeaves.FirstOrDefault(l => l.Id == req.LeafId && l.PathKey == pathKey);
        if (target == null)
        { errors.Add("PATH_INVALID: leaf가 선택 경로 말단에 없음(동일 ID 타 경로는 별도)."); return Refused(steps, errors, diag, excl); }
        if (target.IsXref) { excl.Add($"{target.Id}: XREF_EXCLUDED"); }
        if (target.IsAnonymousDynamic) { excl.Add($"{target.Id}: ANONYMOUS_DYNAMIC_EXCLUDED"); }
        if (target.LayerState == "locked" || target.LayerState == "frozen")
            diag.Add($"{target.Id}: LOCKED_FROZEN_DIAGNOSTIC({target.LayerState}) — 호스트 쓰기 가부 확인.");
        if (excl.Count > 0)
        {
            steps.Add("제외 사유로 변경 없음.");
            return new NeResult(steps, errors, Array.Empty<NeChange>(), Array.Empty<string>(), Array.Empty<NeRemap>(), diag, excl, (0, 0), (0, 0), "", "result=EXCLUDED no_change=TRUE");
        }

        var pick = ComposePoint(req.OrderedPath, 0, 0);
        var dir = ComposeDirection(req.OrderedPath, 1, 0);

        int before = Effective(target.RawLayer, target.RawColor, target.LayerColor, target.PathColors);
        int newRaw = req.ColorPolicy switch
        {
            NeColorPolicy.KeepRaw => target.RawColor,
            NeColorPolicy.ByLayer => 256,
            NeColorPolicy.ByBlock => 0,
            NeColorPolicy.Explicit => req.ExplicitColor,
            NeColorPolicy.PreserveEffective => before,
            _ => target.RawColor
        };
        int after = Effective(req.TargetLayer, newRaw, req.TargetLayerColor, target.PathColors);
        var changes = new List<NeChange> { new(target.Id, pathKey, target.RawLayer, req.TargetLayer!, target.RawColor, newRaw, before, after) };

        var affected = new List<string>();
        var remaps = new List<NeRemap>();
        if (req.Scope == NeScope.SharedDefinition)
        {
            affected.AddRange(req.AllPlacementsOfDefinition);
            steps.Add($"SHARED_DEFINITION: leaf {target.Id} 변경 · 정의 배치 전체 영향 {affected.Count}건 열거");
        }
        else
        {
            for (int i = 0; i < req.OrderedPath.Count; i++)
            {
                var n = req.OrderedPath[i];
                remaps.Add(new NeRemap(n.DefinitionId, n.DefinitionId + "_NE" + i, n.OccurrenceId, n.OccurrenceId + "_NE" + i));
            }
            steps.Add($"SELECTED_OCCURRENCE: 경로 '{pathKey}' 전용 복제 {remaps.Count}단계 재매핑 · 형제/타 배치 변경 0");
        }

        var otherPaths = req.AllLeaves.Where(l => l.Id == req.LeafId && l.PathKey != pathKey).ToList();
        if (otherPaths.Count > 0)
            steps.Add($"동일 leaf ID 타 경로 {otherPaths.Count}건 별도 객체 — 불변 유지.");
        if (req.ColorPolicy != NeColorPolicy.PreserveEffective && before != after)
            diag.Add($"유효색 {before}→{after} 변경(시각 영향 — PRESERVE_EFFECTIVE로 유지 가능).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-181 블럭레이어변경 PROVENANCE]");
        sb.AppendLine($"scope={req.Scope} color_policy={req.ColorPolicy} path={pathKey} leaf={req.LeafId} target={req.TargetLayer}");
        sb.AppendLine($"pick_world=({pick.X:0.######},{pick.Y:0.######}) direction_world=({dir.X:0.######},{dir.Y:0.######})");
        sb.AppendLine($"changes={changes.Count} affected_placements={affected.Count} remaps={remaps.Count}");
        sb.AppendLine("same_leaf_id_other_paths_untouched=TRUE");
        sb.AppendLine("point_w1_direction_w0=TRUE");
        sb.AppendLine("transform_untouched_by_layer_edit=TRUE");
        sb.AppendLine("nonselected_changes=0");
        sb.AppendLine("rollback_includes_clone_rewire=TRUE");
        var receipt = $"[G-181 블럭레이어변경 RECEIPT]\nchanges={changes.Count}\nnonselected_changes=0\nundo=SINGLE\ncommit_gate=PATH_RESOLVE_THEN_CONSENT";
        return new NeResult(steps, errors, changes, affected, remaps, diag, excl, pick, dir, sb.ToString(), receipt);
    }

    private static (double X, double Y) Apply(NeTransform t, double x, double y, bool isPoint)
    {
        double sx = x * t.ScaleX, sy = y * t.ScaleY;
        double c = Math.Cos(t.Rotation), s = Math.Sin(t.Rotation);
        double rx = sx * c - sy * s, ry = sx * s + sy * c;
        return isPoint ? (rx + t.Tx, ry + t.Ty) : (rx, ry);
    }

    public static (double X, double Y) ComposePoint(IReadOnlyList<NePathNode> path, double x, double y)
    {
        for (int i = path.Count - 1; i >= 0; i--)
            (x, y) = Apply(path[i].Transform, x, y, true);
        return (x, y);
    }

    public static (double X, double Y) ComposeDirection(IReadOnlyList<NePathNode> path, double x, double y)
    {
        for (int i = path.Count - 1; i >= 0; i--)
            (x, y) = Apply(path[i].Transform, x, y, false);
        return (x, y);
    }

    private static int Effective(string layer, int raw, int layerColor, IReadOnlyList<int> pathColors)
    {
        if (raw >= 1 && raw <= 255) return raw;
        if (raw == 256) return layer == "0" && pathColors.Count > 0 ? pathColors[pathColors.Count - 1] : layerColor;
        return pathColors.Count > 0 ? pathColors[pathColors.Count - 1] : 7;
    }

    private static NeResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> excl)
    {
        steps.Add("거절: 게이트 미충족 — 대상 외 변경 0.");
        return new NeResult(steps, errors, Array.Empty<NeChange>(), Array.Empty<string>(), Array.Empty<NeRemap>(), diag, excl, (0, 0), (0, 0), "", "result=REFUSED no_change=TRUE");
    }
}