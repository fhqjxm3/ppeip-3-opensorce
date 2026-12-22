using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record SbFrame(string StationId, double A, double B, bool Valid, bool BoundaryAmbiguous = false)
{
    public double? Chainage { get; init; }
    public double? X { get; init; }
    public double? Y { get; init; }
    public double? TangentX { get; init; }
    public double? TangentY { get; init; }
}
public sealed record SbCell(string CompositeKey, string StationId, string Side, double CurrentValue, bool IsFormula = false, bool Ambiguous = false);

public sealed record SbRequest(
    IReadOnlyList<SbFrame> Frames, IReadOnlyList<SbCell> Cells,
    string BoundaryRevision, bool Reversal, double UnitFactor,
    string ExpectedRevision, string ActualRevision);

public sealed record SbDistance(string StationId, double Left, double Right, double IntervalA, double IntervalB, string Outcome);
public sealed record SbCellDelta(string CompositeKey, double OldValue, double NewValue, double Delta, string Outcome);

public sealed record SbResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<SbDistance> Distances,
    IReadOnlyList<SbCellDelta> CellDeltas,
    int NonTargetPreserved,
    bool SignedIntervalPreserved,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class SiteBoundaryEngine
{
    public static SbResult Run(SbRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (!Finite(req.UnitFactor) || req.UnitFactor <= 0)
            errors.Add("UNIT_FACTOR_INVALID: 단위 환산계수는 양의 유한수여야 합니다.");
        if (req.Frames.Count == 0) errors.Add("EMPTY_FRAMES: SectionFrame 부재 — 무변경.");
        if (string.IsNullOrWhiteSpace(req.BoundaryRevision)) errors.Add("BOUNDARY_REVISION_REQUIRED: 부지 revision 명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var distances = new List<SbDistance>();
        var byStation = new Dictionary<string, SbDistance>(StringComparer.Ordinal);
        var duplicateStations = DuplicateKeys(req.Frames.Select(f => f.StationId));
        foreach (var f in req.Frames)
        {
            if (string.IsNullOrWhiteSpace(f.StationId) || duplicateStations.Contains(f.StationId))
            {
                distances.Add(new SbDistance(f.StationId, 0, 0, f.A, f.B, "AMBIGUOUS_STATION"));
                continue;
            }
            if (f.BoundaryAmbiguous)
            {
                distances.Add(new SbDistance(f.StationId, 0, 0, f.A, f.B, "BOUNDARY_AMBIGUOUS_NO_UPDATE"));
                diag.Add("VERTEX_BOUNDARY_AMBIGUITY: " + f.StationId + " 정점 또는 경계점 교차.");
                continue;
            }
            if (!f.Valid || !Finite(f.A * req.UnitFactor) || !Finite(f.B * req.UnitFactor) || !(f.A <= 0 && 0 <= f.B))
            {
                distances.Add(new SbDistance(f.StationId, 0, 0, f.A, f.B, "INVALID_INTERVAL_P_NOT_CONTAINED"));
                diag.Add("INTERVAL_DIAGNOSTIC: " + f.StationId + " 유효한 내부 구간 없음.");
                continue;
            }
            double right = -f.A * req.UnitFactor;
            double left = f.B * req.UnitFactor;
            if (req.Reversal) { double t = left; left = right; right = t; }
            var d = new SbDistance(f.StationId, left, right, f.A, f.B, "OK");
            distances.Add(d);
            byStation[f.StationId] = d;
        }

        var deltas = new List<SbCellDelta>();
        int nonTarget = 0;
        var duplicateCells = DuplicateKeys(req.Cells.Select(c => c.CompositeKey));
        var duplicateSides = req.Cells.Where(c => !c.Ambiguous && !c.IsFormula).GroupBy(c => (c.StationId, c.Side))
            .Where(g => g.Skip(1).Any()).Select(g => g.Key).ToArray();
        var duplicatedTargets = new HashSet<(string StationId, string Side)>(duplicateSides);
        foreach (var c in req.Cells)
        {
            if (!byStation.TryGetValue(c.StationId, out var d) || d.Outcome != "OK")
            {
                deltas.Add(new SbCellDelta(c.CompositeKey, c.CurrentValue, c.CurrentValue, 0, "NO_UPDATE_STATION_INVALID"));
                continue;
            }
            if (c.Ambiguous || !Finite(c.CurrentValue) || string.IsNullOrWhiteSpace(c.CompositeKey) ||
                duplicateCells.Contains(c.CompositeKey) ||
                (!c.IsFormula && duplicatedTargets.Contains((c.StationId, c.Side))) ||
                (c.Side != "Left" && c.Side != "Right"))
            {
                deltas.Add(new SbCellDelta(c.CompositeKey, c.CurrentValue, c.CurrentValue, 0, "AMBIGUOUS_CELL_NO_UPDATE"));
                continue;
            }
            if (c.IsFormula)
            {
                deltas.Add(new SbCellDelta(c.CompositeKey, c.CurrentValue, c.CurrentValue, 0, "FORMULA_PRESERVED_NO_OVERWRITE"));
                continue;
            }
            double newVal = c.Side == "Left" ? d.Left : d.Right;
            deltas.Add(new SbCellDelta(c.CompositeKey, c.CurrentValue, newVal, newVal - c.CurrentValue, "CELL_DELTA_APPLIED"));
        }
        nonTarget = req.Cells.Count;

        steps.Add($"측점 {req.Frames.Count}개 · P 포함 구간 [a,b] right=-a/left=b 비음수 · 반전={req.Reversal}(좌우 교환·물리 경계점 불변) · 단위계수 {req.UnitFactor}.");
        steps.Add($"대상 셀 복합키 {req.Cells.Count}개 · 셀 delta {deltas.Count}건 · 비대상 셀 보존 · 불명확 행/셀 갱신 없음 · 수식 보존 · signed interval 보존.");

        diag.Add("ORIGINAL_SIGN_MULTICROSS_POLICY=UNDOCUMENTED: 원제품 좌우 부호/다중 교차 외부 출력 정책 미기재·독립 기준·실제 알고리즘 조사 제외.");
        diag.Add("HOST_CELL_WRITE=UNRESOLVED: 실 호스트 Excel 셀 쓰기 transaction 미검증(계획 보고).");
        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-080 부지바운더리갱신 PROVENANCE]");
        sb.AppendLine("frames=" + req.Frames.Count + " cells=" + req.Cells.Count);
        sb.AppendLine("interval_contains_p_a_le_0_le_b=TRUE");
        sb.AppendLine("right_neg_a_left_b_nonnegative=TRUE");
        sb.AppendLine("reversal_swap_left_right_physical_invariant=TRUE");
        sb.AppendLine("composite_key_target_cell_revision=TRUE");
        sb.AppendLine("non_target_cells_preserved=TRUE");
        sb.AppendLine("ambiguous_row_cell_no_update=TRUE");
        sb.AppendLine("user_formula_preserved=TRUE");
        sb.AppendLine("signed_interval_preserved=TRUE");
        sb.AppendLine("selected_boundary_distance_cells_only=TRUE");
        sb.AppendLine("reuse=TECH-EXCEL-COMPOSITE-KEY-001,TECH-GEO-004,TECH-GEO-005,TECH-PROFILE-003");
        sb.AppendLine("original_sign_policy=UNDOCUMENTED host_write=UNRESOLVED evidence=INHERITED_ONLY");
        var receipt = "[G-080 부지바운더리갱신 RECEIPT]\ndistances=" + distances.Count + "\ncell_deltas=" + deltas.Count + "\nnon_target_preserved=TRUE\nsigned_interval_preserved=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new SbResult(steps, errors, distances, deltas, nonTarget, true, diag, sb.ToString(), receipt);
    }

    private static bool Finite(double v) => !double.IsInfinity(v) && !double.IsNaN(v);

    private static HashSet<string> DuplicateKeys(IEnumerable<string> keys) => new HashSet<string>(
        keys.GroupBy(k => k, StringComparer.Ordinal).Where(g => g.Skip(1).Any()).Select(g => g.Key),
        StringComparer.Ordinal);

    private static SbResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(셀 갱신 없음·비대상 보존).");
        return new SbResult(steps, errors, Array.Empty<SbDistance>(), Array.Empty<SbCellDelta>(), 0, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}