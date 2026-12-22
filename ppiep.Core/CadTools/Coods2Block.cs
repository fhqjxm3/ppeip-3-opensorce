using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum C2bCoordinateUnit { UNSPECIFIED, MM, M, CM }
public enum C2bDefinitionSource { UNSPECIFIED, EXISTING_DEFAULT, NEW_DEFINITION }

public sealed record C2bRow(int RowIndex, string RowId, double X, double Y, double? Z, double? RotationDeg);
public sealed record C2bDefinition(string BlockName, string Source, double PlacementScale, string Layer);

public sealed record C2bPlacement(string RowId, OdrPoint Point, double BlockScale, double? RotationDeg, string Lineage);
public sealed record C2bDiagnostic(string RowId, string Kind, string Detail);
public sealed record C2bLossEntry(string Kind, string Detail);

public sealed record C2bRequest(
    string ExpectedRevision, string ActualRevision, IReadOnlyList<C2bRow> Rows,
    C2bCoordinateUnit CoordinateUnit, C2bCoordinateUnit TargetUnit,
    double FrameRotationDeg, C2bDefinition Definition, bool AllowDefinitionChange, string SheetRef);

public sealed record C2bResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<C2bPlacement> Placements,
    IReadOnlyList<C2bDiagnostic> Diagnostics, IReadOnlyList<C2bLossEntry> Loss,
    double UnitScale, double PlacementScale, bool UnitScaleApplied, bool PlacementScaleApplied,
    bool DefinitionChangeRequired, bool RowLineageTracked,
    string Manifest, string Provenance, string Receipt);

public static class Coods2BlockEngine
{
    public static C2bResult Run(C2bRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var placements = new List<C2bPlacement>();
        var diags = new List<C2bDiagnostic>();
        var loss = new List<C2bLossEntry>();
        var rows = req.Rows ?? new List<C2bRow>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (req.CoordinateUnit == C2bCoordinateUnit.UNSPECIFIED || req.TargetUnit == C2bCoordinateUnit.UNSPECIFIED)
            errors.Add("UNSUPPORTED_UNIT: 좌표 단위/대상 단위 미지정 — 단위 변환 추정 금지.");
        if (req.Definition == null || string.IsNullOrWhiteSpace(req.Definition.BlockName))
            errors.Add("UNSUPPORTED: 블록 정의(이름) 미지정.");
        if (req.Definition != null && req.Definition.PlacementScale <= 0)
            errors.Add("UNSUPPORTED: 블록 배치 축척 비양수 — 배치 불가.");
        if (rows.Count == 0) errors.Add("UNSUPPORTED: 스냅샷 행 없음.");
        bool definitionChangeRequired = req.Definition != null
            && string.Equals(req.Definition.Source, "NEW_DEFINITION", StringComparison.OrdinalIgnoreCase);
        if (definitionChangeRequired && !req.AllowDefinitionChange)
            errors.Add("UNSUPPORTED: 새 정의 생성이 필요한데 허용되지 않음 — 정의 변경은 배치와 분리된 별도 승인 필요.");

        if (errors.Count > 0) return Refused(steps, errors, diags, loss);

        double unitScale = UnitFactor(req.CoordinateUnit, req.TargetUnit);
        double ps = req.Definition!.PlacementScale;
        double rad = req.FrameRotationDeg * Math.PI / 180.0;

        steps.Add($"Coods2Block(INSERT) · sheet '{req.SheetRef}' · 행 {rows.Count} · 단위 {req.CoordinateUnit}→{req.TargetUnit}(×{unitScale:G6}) · 정의 '{req.Definition.BlockName}'({req.Definition.Source}) 배치축척 {ps:G6}.");

        foreach (var r in rows)
        {
            if (string.IsNullOrWhiteSpace(r.RowId))
            {
                diags.Add(new C2bDiagnostic("", "MISSING_ROW_ID", $"행 index {r.RowIndex}: 행 ID 없음 — 원본 행 추적 불가로 제외"));
                continue;
            }
            if (double.IsNaN(r.X) || double.IsNaN(r.Y) || double.IsInfinity(r.X) || double.IsInfinity(r.Y))
            {
                diags.Add(new C2bDiagnostic(r.RowId, "INVALID_COORDINATE", $"X/Y 비유한값({r.X},{r.Y}) — 해당 행 제외(가짜 0 금지)"));
                continue;
            }
            double ux = r.X * unitScale, uy = r.Y * unitScale;
            double z = (r.Z ?? 0) * unitScale;
            double rx = ux * Math.Cos(rad) - uy * Math.Sin(rad);
            double ry = ux * Math.Sin(rad) + uy * Math.Cos(rad);
            var pt = new OdrPoint(rx, ry, z);
            string lineage = "ROW:" + r.RowId + "@" + req.ExpectedRevision + "->(" + pt.X.ToString("F3", CultureInfo.InvariantCulture) +
                "," + pt.Y.ToString("F3", CultureInfo.InvariantCulture) + "," + pt.Z.ToString("F3", CultureInfo.InvariantCulture) + ")";
            placements.Add(new C2bPlacement(r.RowId, pt, ps, r.RotationDeg, lineage));
        }

        int skipped = diags.Count;
        steps.Add($"배치 계획 {placements.Count}건 · 진단 {skipped}건(좌표/행ID) · 정의 변경 필요={definitionChangeRequired}(배치와 분리).");
        steps.Add($"좌표 단위 변환 ×{unitScale:G6} 는 좌표에만, 배치 축척 {ps:G6} 는 블록에만 적용 — 두 값 독립 기록.");
        if (Math.Abs(req.FrameRotationDeg) > 1e-9)
            steps.Add($"프레임 회전 {req.FrameRotationDeg:F3}도 적용(좌표 변환 단계, 배치 축척과 독립).");
        if (definitionChangeRequired)
            loss.Add(new C2bLossEntry("DEFINITION_CHANGE_SEPARATE", $"'{req.Definition.BlockName}' 정의 신규 생성은 별도 작업/승인(이 계획은 배치만)"));

        var prov = new StringBuilder();
        prov.AppendLine("[G-193 Coods2Block PROVENANCE]");
        prov.AppendLine("unit_scale_and_placement_scale_independent=TRUE");
        prov.AppendLine("row_lineage_tracked=TRUE");
        prov.AppendLine("definition_change_separate_from_placement=TRUE");
        prov.AppendLine("invalid_rows_diagnosed_not_zeroed=TRUE");
        prov.AppendLine("valid_rows_only_instances=TRUE");
        prov.AppendLine("reuse=TECH-EXCEL-COORD-BLOCK-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-193.md 로컬 미존재)");

        var manifest = "[COODS2BLOCK MANIFEST]\nsheet=" + req.SheetRef + "\nrows_in=" + rows.Count +
            "\nplacements=" + placements.Count + "\nskipped=" + skipped +
            "\nunit=" + req.CoordinateUnit + "->" + req.TargetUnit + "×" + unitScale.ToString("G6", CultureInfo.InvariantCulture) +
            "\nplacement_scale=" + ps.ToString("G6", CultureInfo.InvariantCulture) +
            "\nframe_rotation=" + req.FrameRotationDeg.ToString("F3", CultureInfo.InvariantCulture) +
            "\ndefinition=" + req.Definition.BlockName + "(" + req.Definition.Source + ")" +
            "\ndefinition_change_required=" + definitionChangeRequired;

        var receipt = "[G-193 Coods2Block RECEIPT]\nplanned_instances=" + placements.Count +
            "\nwrite_scope=NEW_BLOCK_INSTANCES_PER_VALID_ROW_ONLY" +
            "\ndefinition_changed=" + (definitionChangeRequired ? "FALSE(별도 작업)" : "FALSE") +
            "\nunit_scale_applied_to_coordinates=TRUE\nplacement_scale_applied_to_blocks=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CREATED_BY_RECEIPT_ONLY\ncommit_gate=POLICY_CONSENT_THEN_INSERT";

        return new C2bResult(steps, errors, placements, diags, loss, unitScale, ps, true, true,
            definitionChangeRequired, true, manifest, prov.ToString(), receipt);
    }

    private static C2bResult Refused(List<string> steps, List<string> errors, List<C2bDiagnostic> diags, List<C2bLossEntry> loss) =>
        new(steps, errors, new List<C2bPlacement>(), diags, loss, 0, 0, true, true, false, true,
            "", "result=REFUSED no_change=TRUE", "");

    private static double UnitFactor(C2bCoordinateUnit from, C2bCoordinateUnit to)
    {
        double ToMm(C2bCoordinateUnit u) => u == C2bCoordinateUnit.MM ? 1.0 : u == C2bCoordinateUnit.CM ? 10.0 : 1000.0;
        return ToMm(from) / ToMm(to);
    }
}