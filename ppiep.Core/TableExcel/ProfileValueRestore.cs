using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum RestoreField { Ground, Invert, Groundwater, Rock, CoordX, CoordY }
public enum PriorSnapshotKind { Blank, Formula, Value }

public sealed record PriorSnapshot(PriorSnapshotKind Kind, string Value);

public sealed record RestoreCell(
    string RowId, int Row, RestoreField Field,
    string CurrentFingerprint, string GeneratedFingerprint,
    bool IsManual, PriorSnapshot Prior, string CurrentValue);

public sealed record DependentEdge(string FromRowId, string ToRowId);

public sealed record RestoreRequest(
    string SourceRevision, string GenerationOperation,
    IReadOnlyList<RestoreCell> Cells, IReadOnlyList<DependentEdge> Dependencies,
    IReadOnlyList<RestoreField> TargetFields);

public sealed record RestoreChange(
    string RowId, int Row, RestoreField Field,
    string Before, string AfterKind, string AfterValue, string Action);

public sealed record StaleRef(string RowId, string FromRowId, string Reason);

public sealed record RestoreLoss(string Kind, string Detail);

public sealed record ProfileRestorePlan(
    IReadOnlyList<string> Errors, IReadOnlyList<string> Steps,
    IReadOnlyList<RestoreChange> Changes, IReadOnlyList<StaleRef> StaleRefs,
    IReadOnlyList<RestoreLoss> Losses, string Receipt, string SourceRevision);

public sealed record CoordinatePair(string RowId, int Row, bool XPresent, bool YPresent, bool Complete);
public sealed record SpatialStale(string RowId, string Reason);

public static class ProfileValueRestoreEngine
{
    public static ProfileRestorePlan Plan(RestoreRequest req)
    {
        var errors = new List<string>();
        var steps = new List<string>();
        var changes = new List<RestoreChange>();
        var stale = new List<StaleRef>();
        var losses = new List<RestoreLoss>();

        ProfileRestorePlan Fail() => new ProfileRestorePlan(errors, steps, changes, stale, losses, "", req.SourceRevision ?? "");

        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SOURCE_REVISION: 원본 revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.GenerationOperation)) errors.Add("GENERATION_OP: 생성 operation 명시 필수.");
        if (req.TargetFields == null || req.TargetFields.Count == 0) errors.Add("TARGET_FIELDS: 대상 필드 명시 필수.");
        if (req.Cells == null || req.Cells.Count == 0) errors.Add("CELLS: provenance 셀 부재.");
        if (errors.Count > 0) return Fail();

        var targets = new HashSet<RestoreField>(req.TargetFields!);
        steps.Add($"대상 필드: {string.Join(", ", req.TargetFields)} · 생성 op={req.GenerationOperation} · revision={req.SourceRevision}.");

        var restoredIds = new HashSet<string>();
        foreach (var cell in req.Cells!)
        {
            if (!targets.Contains(cell.Field)) continue;
            if (cell.IsManual)
            {
                losses.Add(new RestoreLoss("MANUAL_PRESERVED", $"행 {cell.Row} '{cell.RowId}' {cell.Field} 수동값 — 복구 금지·보존."));
                continue;
            }
            if (cell.CurrentFingerprint != cell.GeneratedFingerprint)
            {
                losses.Add(new RestoreLoss("FINGERPRINT_MISMATCH", $"행 {cell.Row} '{cell.RowId}' {cell.Field} 현재≠생성 fingerprint — 현재값 보존·복구 금지."));
                continue;
            }
            var prior = cell.Prior;
            string action = prior.Kind switch
            {
                PriorSnapshotKind.Blank => "RESTORE_BLANK",
                PriorSnapshotKind.Formula => "RESTORE_FORMULA",
                _ => "RESTORE_VALUE",
            };
            string afterValue = prior.Kind == PriorSnapshotKind.Blank ? "" : prior.Value;
            changes.Add(new RestoreChange(cell.RowId, cell.Row, cell.Field, cell.CurrentValue, prior.Kind.ToString(), afterValue, action));
            restoredIds.Add(cell.RowId);
        }
        steps.Add($"복구 후보 {changes.Count}셀(fingerprint 일치·수동 제외) — 이전 typed 정확 복구.");

        var adj = new Dictionary<string, List<string>>();
        if (req.Dependencies != null)
            foreach (var e in req.Dependencies)
            {
                if (!adj.TryGetValue(e.FromRowId, out var list)) { list = new List<string>(); adj[e.FromRowId] = list; }
                list.Add(e.ToRowId);
            }
        var visited = new HashSet<string>(restoredIds);
        var queue = new Queue<string>(restoredIds);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (!adj.TryGetValue(cur, out var children)) continue;
            foreach (var child in children)
            {
                if (visited.Contains(child)) continue;
                visited.Add(child);
                stale.Add(new StaleRef(child, cur, "DEPENDENT_STALE: 복구된 선조 셀의 파생 후손 — 무효화(삭제 아님)."));
                losses.Add(new RestoreLoss("DEPENDENT_STALE", $"후손 '{child}'(선조 '{cur}') STALE 플래그 — 조용히 삭제 금지."));
                queue.Enqueue(child);
            }
        }
        steps.Add($"파생 후손 STALE {stale.Count}건(추이적·삭제 아님·무효화 참조 목록).");

        int mismatch = losses.Count(l => l.Kind == "FINGERPRINT_MISMATCH");
        int manual = losses.Count(l => l.Kind == "MANUAL_PRESERVED");
        var rc = new StringBuilder();
        rc.AppendLine("# 지반고/관저고 지우기 receipt (C-039 · TECH-PROFILE-INTERPOLATION-PROVENANCE-001)");
        rc.AppendLine("source_revision=" + req.SourceRevision);
        rc.AppendLine("generation_operation=" + req.GenerationOperation);
        rc.AppendLine("target_fields=" + string.Join(",", req.TargetFields));
        rc.AppendLine("restored=" + changes.Count);
        rc.AppendLine("dependent_stale=" + stale.Count);
        rc.AppendLine("fingerprint_mismatch=" + mismatch);
        rc.AppendLine("manual_preserved=" + manual);
        rc.AppendLine("restore_policy=GENERATED_FINGERPRINT_MATCH_ONLY (일치 생성상태만 이전 typed 복구)");
        rc.AppendLine("prior_snapshot=EXACT (blank/formula/value 기록 그대로·0 변환 금지)");
        rc.AppendLine("descendants=STALE_NOT_DELETED (파생 후손 무효화 플래그·조용한 삭제 금지)");
        rc.AppendLine("persistence=NEW_FILE_ONLY (원본 불변·해시 대조·in-place 저장 없음)");
        foreach (var c in changes)
            rc.AppendLine($"change row={c.Row} id={c.RowId} field={c.Field} before='{c.Before}' after_kind={c.AfterKind} after='{c.AfterValue}' action={c.Action}");
        foreach (var s in stale)
            rc.AppendLine($"stale id={s.RowId} from={s.FromRowId}");
        string receipt = rc.ToString();

        return new ProfileRestorePlan(errors, steps, changes, stale, losses, receipt, req.SourceRevision);
    }

    public static (IReadOnlyList<CoordinatePair> Pairs, IReadOnlyList<SpatialStale> Spatial) AnalyzeCoordinatePairs(
        IReadOnlyList<RestoreCell> cells, IReadOnlyList<RestoreChange> changes)
    {
        var changed = new Dictionary<string, RestoreChange>();
        foreach (var c in changes) changed[c.RowId + ":" + c.Field] = c;
        var byRow = new Dictionary<int, (string RowId, string X, string Y)>();
        foreach (var cell in cells)
        {
            if (cell.Field != RestoreField.CoordX && cell.Field != RestoreField.CoordY) continue;
            string post = changed.TryGetValue(cell.RowId + ":" + cell.Field, out var ch) ? ch.AfterValue : cell.CurrentValue;
            if (!byRow.TryGetValue(cell.Row, out var cur)) cur = (cell.RowId, "", "");
            if (cell.Field == RestoreField.CoordX) cur = (cur.RowId, post, cur.Y);
            else cur = (cur.RowId, cur.X, post);
            byRow[cell.Row] = cur;
        }
        var pairs = new List<CoordinatePair>();
        var spatial = new List<SpatialStale>();
        foreach (var kv in byRow.OrderBy(k => k.Key))
        {
            var (rowId, x, y) = kv.Value;
            bool xp = x.Trim().Length > 0, yp = y.Trim().Length > 0;
            bool complete = xp && yp;
            pairs.Add(new CoordinatePair(rowId, kv.Key, xp, yp, complete));
            if (!complete)
                spatial.Add(new SpatialStale(rowId, $"INCOMPLETE_PAIR: 행 {kv.Key} X={(xp ? "있음" : "없음")} Y={(yp ? "있음" : "없음")} — 좌표 기반 공간결과 STALE(독립 표고 유지)."));
        }
        return (pairs, spatial);
    }
}
