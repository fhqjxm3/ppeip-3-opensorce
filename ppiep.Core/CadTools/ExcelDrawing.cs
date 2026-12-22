using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum EdwKind { MANHOLE, PIPE, LABEL }
public sealed record EdwNode(string NodeId, string Number, double X, double Y, double? Z);
public sealed record EdwLink(string LinkId, string Number, string FromNodeId, string ToNodeId,
    double HydraulicLength, double InnerDiameter, double? DisplayWidth);
public sealed record EdwExisting(string BoundId, string Revision, bool UserEdited);

public sealed record EdwObject(string Kind, string BoundKey, string Number, double? Length, double? Diameter,
    double? DisplayWidth, string Lineage, string XDataSchema);
public sealed record EdwDiff(string BoundKey, string Action, string Detail);
public sealed record EdwDiagnostic(string Target, string Kind, string Detail);
public sealed record EdwLoss(string Kind, string Detail);

public sealed record EdwRequest(
    string ExpectedDrawingRevision, string DrawingRevision, bool CrsExplicit, string CrsText,
    bool UnitExplicit, string DisplayUnit, EdwLayerStyle Style,
    IReadOnlyList<EdwNode> Nodes, IReadOnlyList<EdwLink> Links, IReadOnlyList<EdwExisting> Existing,
    string StyleRevision);

public sealed record EdwLayerStyle(string ManholeLayer, string PipeLayer, string LabelLayer, double TextHeight);

public sealed record EdwResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<EdwObject> Plan,
    IReadOnlyList<EdwDiff> Diffs, IReadOnlyList<EdwDiagnostic> Diagnostics, IReadOnlyList<EdwLoss> Loss,
    bool HydraulicSeparateFromDisplay, bool SameNumberNotIdentity, bool ReconcileByBoundIds,
    bool ExcelUnchanged, bool XDataCandidateOnly,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class ExcelDrawingEngine
{
    public static EdwResult Run(EdwRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var plan = new List<EdwObject>();
        var diffs = new List<EdwDiff>();
        var diags = new List<EdwDiagnostic>();
        var loss = new List<EdwLoss>();
        var nodes = req.Nodes ?? new List<EdwNode>();
        var links = req.Links ?? new List<EdwLink>();
        var existing = req.Existing ?? new List<EdwExisting>();
        var style = req.Style ?? new EdwLayerStyle("", "", "", 0);

        if (string.IsNullOrWhiteSpace(req.ExpectedDrawingRevision) || req.DrawingRevision != req.ExpectedDrawingRevision)
            errors.Add($"STALE_DRAWING: 도면 revision '{req.DrawingRevision}' ≠ '{req.ExpectedDrawingRevision}' — 재선택.");
        if (!req.CrsExplicit || string.IsNullOrWhiteSpace(req.CrsText))
            errors.Add("UNKNOWN_CRS: CRS 미명시 — 좌표계 추정 금지.");
        if (!req.UnitExplicit || string.IsNullOrWhiteSpace(req.DisplayUnit))
            errors.Add("DISPLAY_UNIT_UNKNOWN: 표시 단위 미명시 — 자동 기본값 채택 금지.");
        if (nodes.Count == 0 || links.Count == 0) errors.Add("UNSUPPORTED: node/link table 비어 있음.");
        if (string.IsNullOrWhiteSpace(style.ManholeLayer) || string.IsNullOrWhiteSpace(style.PipeLayer))
            errors.Add("UNSUPPORTED: 표현 스타일(레이어) 미지정.");

        var dupNode = nodes.GroupBy(n => n.NodeId).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        var dupLink = links.GroupBy(l => l.LinkId).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dupNode.Count > 0 || dupLink.Count > 0)
            errors.Add($"DUPLICATE_KEY: 중복 ID(node:{string.Join(",", dupNode)} link:{string.Join(",", dupLink)}) — 키 재사용 금지.");

        var nodeIds = new HashSet<string>(nodes.Select(n => n.NodeId));
        foreach (var l in links)
            if (!nodeIds.Contains(l.FromNodeId) || !nodeIds.Contains(l.ToNodeId))
                errors.Add($"UNRESOLVED_ENDPOINT: link '{l.LinkId}' 끝점({l.FromNodeId}→{l.ToNodeId}) 미해결 — 생성 금지.");

        if (string.IsNullOrWhiteSpace(req.StyleRevision))
            errors.Add("STYLE_REVISION_REQUIRED: 스타일 개정(revision) 명시 필수 — 스타일 혼동 금지.");
        if (errors.Count > 0)
        {
            foreach (var g in nodes.GroupBy(n => n.Number).Where(g => g.Count() > 1))
                diags.Add(new EdwDiagnostic("NODE_NUMBER:" + g.Key, "SAME_NUMBER_NOT_IDENTITY",
                    $"번호 '{g.Key}'가 {g.Count()}개 ID({string.Join(",", g.Select(x => x.NodeId))})에 사용 — 번호는 identity 아님"));
            return Refused(steps, errors, diags);
        }

        foreach (var g in nodes.GroupBy(n => n.Number).Where(g => g.Count() > 1))
            diags.Add(new EdwDiagnostic("NODE_NUMBER:" + g.Key, "SAME_NUMBER_NOT_IDENTITY",
                $"번호 '{g.Key}'가 {g.Count()}개 ID({string.Join(",", g.Select(x => x.NodeId))})에 사용 — 번호는 identity 아님"));

        string schema = "PT_NET_ID_V1";

        foreach (var n in nodes)
            plan.Add(new EdwObject(EdwKind.MANHOLE.ToString(), "NODE:" + n.NodeId, n.Number, null, null, null,
                "NODE:" + n.NodeId + "@" + req.DrawingRevision + "->" + style.ManholeLayer, schema));

        foreach (var l in links)
        {
            plan.Add(new EdwObject(EdwKind.PIPE.ToString(), "LINK:" + l.LinkId, l.Number, l.HydraulicLength, l.InnerDiameter,
                l.DisplayWidth, "LINK:" + l.LinkId + "@" + req.DrawingRevision + "->" + style.PipeLayer, schema));
            plan.Add(new EdwObject(EdwKind.LABEL.ToString(), "LINKLABEL:" + l.LinkId, l.Number, l.HydraulicLength, l.InnerDiameter,
                l.DisplayWidth, "LABEL:" + l.LinkId + "@" + req.DrawingRevision, schema));
            if (l.DisplayWidth == null)
                diags.Add(new EdwDiagnostic(l.LinkId, "DISPLAY_WIDTH_UNSPECIFIED",
                    "CAD 표시 폭 미명시 — 수리 내경/길이와 분리하여 표시폭 없이 기록(치수 창작 금지)"));
        }

        var existingByKey = existing.ToDictionary(e => e.BoundId, e => e);
        foreach (var o in plan)
        {
            if (existingByKey.TryGetValue(o.BoundKey, out var ex))
            {
                if (ex.UserEdited)
                {
                    diffs.Add(new EdwDiff(o.BoundKey, "EDIT_CONFLICT", $"사용자 편집된 객체(revision {ex.Revision}) — 덮어쓰기 금지, 수동 확인 필요"));
                    diags.Add(new EdwDiagnostic(o.BoundKey, "EDIT_CONFLICT", "user-edited 객체 충돌 — 자동 갱신 제외"));
                }
                else if (ex.Revision != req.DrawingRevision)
                    diffs.Add(new EdwDiff(o.BoundKey, "UPDATE", $"revision {ex.Revision}→{req.DrawingRevision} 차분 갱신"));
                else
                    diffs.Add(new EdwDiff(o.BoundKey, "UNCHANGED", "동일 revision — 변경 없음"));
            }
            else diffs.Add(new EdwDiff(o.BoundKey, "CREATE", "신규 생성"));
        }

        steps.Add($"ExcelDrawing(CREATE) · 도면 rev {req.DrawingRevision} · CRS {req.CrsText} · 단위 {req.DisplayUnit} · node {nodes.Count} · link {links.Count} · 계획 {plan.Count}(manhole {nodes.Count}/pipe {links.Count}/label {links.Count}).");
        steps.Add($"XData 독립 스키마 후보 '{schema}' — **후보 연결만**(xdata_written=FALSE, 실쓰기 미확정).");
        steps.Add("수리 길이/내경과 CAD 표시 폭 분리 기록(표시폭 미명시 시 창작 금지) · 번호는 identity 아님(ID로 식별).");
        steps.Add($"재실행 차분: CREATE {diffs.Count(d => d.Action == "CREATE")} · UPDATE {diffs.Count(d => d.Action == "UPDATE")} · UNCHANGED {diffs.Count(d => d.Action == "UNCHANGED")} · EDIT_CONFLICT {diffs.Count(d => d.Action == "EDIT_CONFLICT")} — bound ID로만 조정(중복 생성 없음).");

        var prov = new StringBuilder();
        prov.AppendLine("[G-340 ExcelDrawing PROVENANCE]");
        prov.AppendLine("hydraulic_length_diameter_separate_from_display_width=TRUE");
        prov.AppendLine("same_number_is_not_identity=TRUE");
        prov.AppendLine("reconcile_by_bound_ids_not_blind_duplicate=TRUE");
        prov.AppendLine("user_edited_conflict_reported=TRUE");
        prov.AppendLine("excel_unchanged=TRUE");
        prov.AppendLine("xdata_schema_candidate=" + schema + "(쓰기 미확정)");
        prov.AppendLine("reuse=TECH-HOST-001|H13-T03|H13-T04|H13-T09|P11-T04");

        var manifest = "[EXCELDRAWING MANIFEST]\ndrawing_rev=" + req.DrawingRevision + "\ncrs=" + req.CrsText +
            "\nunit=" + req.DisplayUnit + "\nnodes=" + nodes.Count + "\nlinks=" + links.Count +
            "\nplan_objects=" + plan.Count + "\ncreates=" + diffs.Count(d => d.Action == "CREATE") +
            "\nupdates=" + diffs.Count(d => d.Action == "UPDATE") +
            "\nunchanged=" + diffs.Count(d => d.Action == "UNCHANGED") +
            "\nconflicts=" + diffs.Count(d => d.Action == "EDIT_CONFLICT") +
            "\nstyle=" + style.ManholeLayer + "/" + style.PipeLayer + "/" + style.LabelLayer +
            " h=" + style.TextHeight.ToString("G4", CultureInfo.InvariantCulture) +
            "\ndiagnostics=" + diags.Count;

        var receipt = "[G-340 ExcelDrawing RECEIPT]\nplanned_objects=" + plan.Count +
            "\nwrite_scope=NEW_OWNED_CAD_REPRESENTATION_AND_LINEAGE_ONLY" +
            "\nexcel_modified=FALSE\nxdata_written=FALSE\nblind_duplicate_created=FALSE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CREATED_BY_RECEIPT_THEN_REBIND_BY_SCHEMA";

        return new EdwResult(steps, errors, plan, diffs, diags, loss, true, true, true, true, true,
            "NOT_APPLIED(plan only)", manifest, prov.ToString(), receipt);
    }

    private static EdwResult Refused(List<string> steps, List<string> errors, List<EdwDiagnostic> diags) =>
        new(steps, errors, new List<EdwObject>(), new List<EdwDiff>(), diags, new List<EdwLoss>(),
            true, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}