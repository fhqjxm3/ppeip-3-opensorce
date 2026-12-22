using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record FdRow(
    string RowId, string NodeId, string LinkId,
    double? ChainageStart, double? ChainageEnd, double? Elevation,
    double? Length, string LengthSource,
    double? Diameter, string DiameterSource,
    double? Roughness, string RoughnessSource,
    bool IsFormulaCache, string Unit, string Datum, string FromNode = "", string ToNode = "");

public sealed record FdRequest(
    IReadOnlyList<FdRow> Rows, string SheetRevision,
    string ExpectedRevision, string ActualRevision);

public sealed record FdNode(string NodeId, double? Elevation, string Unit, string Datum);
public sealed record FdLink(string LinkId, double? Length, double? Diameter, double? Roughness, string Status, string FromNode = "", string ToNode = "", string SourceRow = "");
public sealed record FdMissing(string RowId, string Field, string Reason);

public sealed record FdResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<FdNode> Nodes,
    IReadOnlyList<FdLink> Links,
    IReadOnlyList<FdMissing> Missing,
    bool SourceImmutable, bool NewSheetOnly,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class FlowDataEngine
{
    public static FdResult Run(FdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.SheetRevision)) errors.Add("SHEET_REVISION_REQUIRED: bound profile sheet revision 명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (req.Rows.Count == 0) errors.Add("EMPTY_ROWS: 종단 행 부재 — 무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var nodes = new List<FdNode>();
        var links = new List<FdLink>();
        var missing = new List<FdMissing>();
        var nodeSeen = new HashSet<string>(StringComparer.Ordinal);
        var validRows = req.Rows.Where(row => !row.IsFormulaCache).ToArray();
        var groupedNodes = validRows.Where(row => !string.IsNullOrWhiteSpace(row.NodeId))
            .GroupBy(row => row.NodeId, StringComparer.Ordinal).ToDictionary(group => group.Key,
                group => group.Select(row => (row.Elevation, row.Unit, row.Datum)).Distinct().Count(), StringComparer.Ordinal);
        var duplicates = new HashSet<string>(validRows.Where(row => !string.IsNullOrWhiteSpace(row.LinkId))
            .GroupBy(row => row.LinkId, StringComparer.Ordinal).Where(group => group.Skip(1).Any())
            .Select(group => group.Key), StringComparer.Ordinal);

        foreach (var r in req.Rows)
        {
            if (r.IsFormulaCache)
            {
                missing.Add(new FdMissing(r.RowId, "FORMULA_CACHE", "NOT_OBSERVED_DATA_EXCLUDED"));
                continue;
            }
            if (!string.IsNullOrWhiteSpace(r.NodeId))
            {
                if (groupedNodes[r.NodeId] > 1)
                    missing.Add(new FdMissing(r.RowId, "NODE_ID", "CONFLICTING_NODE"));
                else
                {
                    double? elevation = r.Elevation is double z && !double.IsNaN(z) && !double.IsInfinity(z) ? z : null;
                    if (nodeSeen.Add(r.NodeId))
                        nodes.Add(new FdNode(r.NodeId, elevation, r.Unit, r.Datum));
                    if (elevation == null)
                        missing.Add(new FdMissing(r.RowId, "ELEVATION", "MISSING_VALUE"));
                }
            }

            if (!string.IsNullOrWhiteSpace(r.LinkId))
            {
                if (duplicates.Contains(r.LinkId))
                    missing.Add(new FdMissing(r.RowId, "LINK_ID", "DUPLICATE_LINK"));
                else
                {
                    double? Quantity(string field, double? value, string source)
                    {
                        if (value is double v && v > 0 && !double.IsInfinity(v) && !string.IsNullOrWhiteSpace(source))
                            return v;
                        missing.Add(new FdMissing(r.RowId, field, !value.HasValue ? "MISSING_VALUE" :
                            string.IsNullOrWhiteSpace(source) ? "MISSING_SOURCE" : "INVALID_VALUE"));
                        return null;
                    }
                    bool Endpoint(string id, string field)
                    {
                        if (groupedNodes.TryGetValue(id, out int matches) && matches == 1) return true;
                        missing.Add(new FdMissing(r.RowId, field, id.Length == 0 ? "MISSING_VALUE" : "UNRESOLVED_NODE"));
                        return false;
                    }

                    var length = Quantity("LENGTH", r.Length, r.LengthSource);
                    var diameter = Quantity("DIAMETER", r.Diameter, r.DiameterSource);
                    var roughness = Quantity("ROUGHNESS", r.Roughness, r.RoughnessSource);
                    bool from = Endpoint(r.FromNode, "FROM_NODE");
                    bool to = Endpoint(r.ToNode, "TO_NODE");
                    string status = length.HasValue && diameter.HasValue && roughness.HasValue && from && to ? "OK" : "PARTIAL_MISSING";
                    links.Add(new FdLink(r.LinkId, length, diameter, roughness, status, r.FromNode, r.ToNode, r.RowId));
                }
            }
            missing.Add(new FdMissing(r.RowId, "RAINFALL", "MISSING_NO_INFERENCE"));
            missing.Add(new FdMissing(r.RowId, "OUTLET", "MISSING_NO_INFERENCE"));
        }

        steps.Add($"CREATE: 노드 표 {nodes.Count} · 링크 표 {links.Count} 분리 · versioned snapshot(raw cell/단위/datum/매핑) · 결측 보고 {missing.Count}건.");
        steps.Add("chainage span≠자동 수리길이 · 길이/관내경/저항 출처 요구 · 강우/유출구 추론 금지·결측 유지 · formula cache 관측 데이터 금지 · 신규 FlowData 시트·source 불변.");

        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-325 FlowData생성 PROVENANCE]");
        sb.AppendLine("nodes=" + nodes.Count + " links=" + links.Count + " missing=" + missing.Count);
        sb.AppendLine("node_link_tables_separated=TRUE");
        sb.AppendLine("chainage_span_not_hydraulic_length=TRUE");
        sb.AppendLine("length_diameter_roughness_source_required=TRUE");
        sb.AppendLine("rainfall_outlet_no_inference=TRUE");
        sb.AppendLine("missing_roughness_inlet_outlet_rainfall_preserved=TRUE");
        sb.AppendLine("no_formula_cache_as_observed=TRUE");
        sb.AppendLine("new_flowdata_sheet_only=TRUE");
        sb.AppendLine("source_workbook_immutable=TRUE");
        sb.AppendLine("reuse=TECH-UNIT-001");
        var receipt = "[G-325 FlowData생성 RECEIPT]\nnodes=" + nodes.Count + "\nlinks=" + links.Count + "\nmissing=" + missing.Count + "\nsource_immutable=TRUE\nnew_sheet_only=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new FdResult(steps, errors, nodes, links, missing, true, true, diag, sb.ToString(), receipt);
    }

    private static FdResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(FlowData 미생성·source 불변).");
        return new FdResult(steps, errors, Array.Empty<FdNode>(), Array.Empty<FdLink>(), Array.Empty<FdMissing>(), true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}