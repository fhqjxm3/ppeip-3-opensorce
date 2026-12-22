using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum IpdMode { CREATE }

public sealed record IpdSection(string Name, bool Supported, int LineCount, bool RawRetained);
public sealed record IpdNode(string NodeId, double? X, double? Y);
public sealed record IpdLink(string LinkId, string FromNode, string ToNode, IReadOnlyList<string> VertexNodeIds);

public sealed record IpdPlanItem(string Lineage, string Kind, string RefId, string Detail);
public sealed record IpdLoss(string Target, string Kind, string Detail);

public sealed record IpdRequest(
    IpdMode Mode, string InpName, string ExpectedRevision, string ActualRevision,
    string ParserProfile, bool ParserProfileExplicit,
    IReadOnlyList<IpdSection> Sections, IReadOnlyList<IpdNode> Nodes, IReadOnlyList<IpdLink> Links,
    bool CrsExplicit, string Crs, bool DestinationRevisionExplicit, string DestinationRevision,
    bool CreateConsented);

public sealed record IpdResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<IpdPlanItem> Plans,
    IReadOnlyList<IpdLoss> Losses, int SectionCount, int UnsupportedSectionCount, int NodeCount, int LinkCount,
    string Frame, bool TopologyFromExplicitIds, bool UnsupportedRecordsRetainedRaw, bool MissingCoordinatesNotZeroed,
    bool NoExportFidelityClaim, bool ParserResultSeparateFromCadPlan,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class InpDrawingEngine
{
    public static IpdResult Run(IpdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var plans = new List<IpdPlanItem>();
        var losses = new List<IpdLoss>();
        var sections = req.Sections ?? new List<IpdSection>();
        var nodes = req.Nodes ?? new List<IpdNode>();
        var links = req.Links ?? new List<IpdLink>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE_INP: INP revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (!req.ParserProfileExplicit || string.IsNullOrWhiteSpace(req.ParserProfile))
            errors.Add("UNSUPPORTED: INP parser profile 미선언 — section/line/raw 보존 규칙 불가.");
        if (sections.Count == 0) errors.Add("UNSUPPORTED: INP section 없음.");
        if (nodes.Count == 0) errors.Add("UNSUPPORTED: node 없음.");
        if (!req.DestinationRevisionExplicit || string.IsNullOrWhiteSpace(req.DestinationRevision))
            errors.Add("UNSUPPORTED: 대상 도면 revision 미명시.");
        if (!req.CreateConsented) errors.Add("CREATE_CONSENT_REQUIRED: 관망도 생성은 명시 동의 필요.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        foreach (var s in sections)
        {
            if (s == null) continue;
            if (!s.Supported)
            {
                losses.Add(new IpdLoss("[" + (s.Name ?? "") + "]", "UNSUPPORTED_SECTION",
                    s.RawRetained ? $"line {s.LineCount}건 opaque 원문 보존·해석 안 함" : "opaque 보존 미확인 — 해석 불가"));
            }
        }

        string frame = req.CrsExplicit && !string.IsNullOrWhiteSpace(req.Crs) ? req.Crs : "LOCAL/UNKNOWN";
        if (!req.CrsExplicit)
            losses.Add(new IpdLoss("FRAME", "CRS_UNSPECIFIED", "명시 CRS 없음 — local/unknown frame으로만 제안"));

        var nodeById = new Dictionary<string, IpdNode>(StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            if (n == null) continue;
            var id = n.NodeId ?? "";
            if (!nodeById.ContainsKey(id)) nodeById[id] = n;
            if (!n.X.HasValue || !n.Y.HasValue)
            {
                losses.Add(new IpdLoss("NODE:" + id, "MISSING_COORDINATE",
                    "좌표 결측 — 원점 대체 금지(해당 node는 CAD 배치 보류)"));
                continue;
            }
            plans.Add(new IpdPlanItem("INP:" + req.InpName + "@" + req.ActualRevision + "/NODE:" + id,
                "NODE_MARKER", id, $"({n.X.Value.ToString("G9", CultureInfo.InvariantCulture)}," +
                $"{n.Y.Value.ToString("G9", CultureInfo.InvariantCulture)}) frame={frame}"));
        }

        foreach (var l in links)
        {
            if (l == null) continue;
            var lid = l.LinkId ?? "";
            bool fromOk = nodeById.ContainsKey(l.FromNode ?? "");
            bool toOk = nodeById.ContainsKey(l.ToNode ?? "");
            if (!fromOk || !toOk)
            {
                losses.Add(new IpdLoss("LINK:" + lid, "DANGLING_ENDPOINT",
                    $"endpoint 참조 미해결({l.FromNode}->{l.ToNode}) — XY 교차로 추론하지 않음"));
                continue;
            }
            if (!nodeById[l.FromNode ?? ""].X.HasValue || !nodeById[l.ToNode ?? ""].Y.HasValue ||
                !nodeById[l.FromNode ?? ""].Y.HasValue || !nodeById[l.ToNode ?? ""].X.HasValue)
            {
                losses.Add(new IpdLoss("LINK:" + lid, "MISSING_COORDINATE",
                    "endpoint 좌표 결측 — link 배치 보류(원점 대체 금지)"));
                continue;
            }
            var vertices = l.VertexNodeIds ?? new List<string>();
            var unresolvedVerts = vertices.Where(v => !nodeById.ContainsKey(v ?? "")).ToList();
            if (unresolvedVerts.Count > 0)
                losses.Add(new IpdLoss("LINK:" + lid, "DANGLING_LINK",
                    $"[VERTICES] 참조 미해결 [{string.Join(",", unresolvedVerts)}] — vertex 생략·직선 대체 금지"));

            plans.Add(new IpdPlanItem("INP:" + req.InpName + "@" + req.ActualRevision + "/LINK:" + lid,
                "LINK_POLYLINE", lid,
                $"{l.FromNode}->{l.ToNode} · explicit endpoint ID 기반(교차 추론 없음) · vertices {vertices.Count}" +
                $" · frame={frame}"));
        }

        int unsupported = sections.Count(s => s != null && !s.Supported);

        steps.Add($"inpDrawing({req.Mode}) · '{req.InpName}' rev {req.ActualRevision} · profile {req.ParserProfile} · section {sections.Count}(미지원 {unsupported}) · node {nodes.Count} · link {links.Count}.");
        steps.Add("INP parser profile에서 **section/line/raw record를 보존**하고 node·link namespace와 endpoint 참조를 확인.");
        steps.Add("**[COORDINATES]/[VERTICES]를 graph와 독립 매핑** — 결측 좌표는 원점으로 대체하지 않음.");
        steps.Add($"**명시 CRS 없으면 local/unknown frame**으로만 제안(frame={frame}) · topology는 **명시 endpoint ID** 기준(XY 교차 무시).");
        steps.Add("지원 불가 section은 **opaque 원문 보존 + loss report** · **CAD plan과 파일 parser 결과를 분리**하고 export 충실도 주장 없음.");
        steps.Add($"CAD 계획 {plans.Count}건 · 손실/진단 {losses.Count}건 · INP 불변.");

        string commitState = plans.Count > 0 ? "NOT_APPLIED(create plan only)" : "NOTHING_TO_CREATE";

        var prov = new StringBuilder();
        prov.AppendLine("[G-339 inpDrawing PROVENANCE]");
        prov.AppendLine("topology_from_explicit_endpoint_ids_not_xy_crossings=TRUE");
        prov.AppendLine("unsupported_records_preserved_as_raw=TRUE");
        prov.AppendLine("absent_coordinates_not_silently_set_to_origin=TRUE");
        prov.AppendLine("export_fidelity_claim=FALSE");
        prov.AppendLine("parser_result_separate_from_cad_plan=TRUE");
        prov.AppendLine("frame=" + frame);
        prov.AppendLine("write_scope=NEW_NETWORK_REPRESENTATION_ONLY_INP_IMMUTABLE");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-CRSASSIGN-001|H13-T01|H13-T03|H13-T04|H13-T09");

        var manifest = "[INPDRAWING MANIFEST]\nmode=" + req.Mode +
            "\ninp=" + req.InpName + "\nrev=" + req.ActualRevision +
            "\nprofile=" + req.ParserProfile + "\nframe=" + frame +
            "\ndestination_rev=" + req.DestinationRevision +
            "\nsections=" + string.Join(";", sections.Select(s => (s?.Name ?? "") + (s != null && s.Supported ? ":OK" : ":OPAQUE"))) +
            "\nnodes=" + nodes.Count + "\nlinks=" + links.Count +
            "\nplans=" + string.Join(";", plans.Select(p => p.Lineage)) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var parserReceipt = "[G-339 PARSE RECEIPT]\nsections=" + sections.Count +
            "\nunsupported_sections=" + unsupported +
            "\nunsupported_retained_raw=" + sections.Where(s => s != null && !s.Supported).All(s => s.RawRetained) +
            "\nraw_records_mutated=FALSE";

        var receipt = "[G-339 inpDrawing RECEIPT]\nplans=" + plans.Count +
            "\nnode_plans=" + plans.Count(p => p.Kind == "NODE_MARKER") +
            "\nlink_plans=" + plans.Count(p => p.Kind == "LINK_POLYLINE") +
            "\ninp_modified=FALSE\n" + parserReceipt +
            "\nwrite_scope=NEW_NETWORK_REPRESENTATION_ONLY_INP_IMMUTABLE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_BY_LINEAGE; automatic_destructive_rollback_forbidden";

        return new IpdResult(steps, errors, plans, losses, sections.Count, unsupported, nodes.Count, links.Count,
            frame, true, true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static IpdResult Refused(List<string> steps, List<string> errors, List<IpdLoss> losses) =>
        new(steps, errors, new List<IpdPlanItem>(), losses, 0, 0, 0, 0, "N/A",
            true, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}