using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LpdMode { CREATE }

public sealed record LpdRow(int RowIndex, string NodeId, string RouteKey, double? X, double? Y,
    double? DisplayWidth, double? PhysicalOd);
public sealed record LpdStyle(string CenterLineLayer, string LabelLayer, double LabelHeight, string Grammar);

public sealed record LpdSegment(string RouteKey, string SegmentId, IReadOnlyList<string> NodeIds,
    IReadOnlyList<string> Points, string Lineage, string Detail);
public sealed record LpdLabelPlan(string NodeId, string RouteKey, string Text, double X, double Y,
    string Lineage, string Detail);
public sealed record LpdLoss(string Target, string Kind, string Detail);

public sealed record LpdRequest(
    string ExpectedRevision, string WorkbookRevision, string WorkbookId, string SheetId,
    IReadOnlyList<LpdRow> Rows, IReadOnlyList<string> OrderedNodeIds,
    bool OrderExplicit, LpdStyle Style, bool StyleExplicit,
    bool IfcRequested, LpdMode Mode, bool CreateConsented);

public sealed record LpdResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<LpdSegment> Segments, IReadOnlyList<LpdLabelPlan> Labels, IReadOnlyList<LpdLoss> Losses,
    bool DisplayWidthSeparateFromPhysicalOd, bool NoArbitraryReconnect, bool NoRowPositionAsId,
    bool NoAutoMergeSameXy, bool IfcUnresolved, bool WorkbookImmutable,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class LinePlanDrawingEngine
{
    public static LpdResult Run(LpdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var segments = new List<LpdSegment>();
        var labels = new List<LpdLabelPlan>();
        var losses = new List<LpdLoss>();
        var rows = req.Rows ?? new List<LpdRow>();
        var style = req.Style ?? new LpdStyle("", "", 0, "");

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.WorkbookRevision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: workbook revision '{req.WorkbookRevision}' ≠ '{req.ExpectedRevision}' — 재스냅샷 필요.");
        if (string.IsNullOrWhiteSpace(req.WorkbookId) || string.IsNullOrWhiteSpace(req.SheetId))
            errors.Add("UNSUPPORTED: workbook/sheet identity 미지정.");
        if (!req.OrderExplicit || (req.OrderedNodeIds == null || req.OrderedNodeIds.Count == 0))
            errors.Add("UNSUPPORTED: 명시 순서/연결 관계 미지정 — 좌표 근접으로 임의 연결 금지.");
        if (!req.StyleExplicit || style.LabelHeight <= 0 || string.IsNullOrWhiteSpace(style.CenterLineLayer))
            errors.Add("UNSUPPORTED: CAD 스타일(중심선 레이어/라벨 높이) 미명시.");
        if (rows.Count == 0) errors.Add("UNSUPPORTED: 종단시트 행 없음.");
        if (!req.CreateConsented) errors.Add("CREATE_CONSENT_REQUIRED: 평면도 생성은 명시 동의 필요.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        var byId = new Dictionary<string, LpdRow>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            if (r == null) continue;
            if (string.IsNullOrWhiteSpace(r.NodeId))
            {
                losses.Add(new LpdLoss("ROW#" + r.RowIndex, "ROW_POSITION_NOT_ID",
                    "행 위치를 영구 ID로 사용 금지 — node ID 없는 행 제외"));
                continue;
            }
            if (!byId.ContainsKey(r.NodeId)) byId[r.NodeId] = r;
            else losses.Add(new LpdLoss(r.NodeId, "DUPLICATE_NODE_ID", "동일 node ID 중복 — 첫 항목만 사용"));
        }

        bool physicalUnknown = false;
        bool xyMissing = false;
        bool disconnected = false;
        bool sameXyNotMerged = false;

        string currentRoute = "";
        var chain = new List<LpdRow>();
        int segIndex = 0;

        void Flush()
        {
            if (chain.Count < 2) { chain.Clear(); return; }
            segIndex++;
            var ids = chain.Select(c => c.NodeId ?? "").ToList();
            var pts = chain.Select(c => "(" + c.X!.Value.ToString("G9", CultureInfo.InvariantCulture) + "," +
                                        c.Y!.Value.ToString("G9", CultureInfo.InvariantCulture) + ")").ToList();
            segments.Add(new LpdSegment(currentRoute, "SEG-" + segIndex, ids, pts,
                "XLSX:" + req.WorkbookId + "#" + req.SheetId + "@" + req.WorkbookRevision + "/SEG-" + segIndex,
                "명시 순서 연결 " + chain.Count + "노드"));
            chain.Clear();
        }

        var xyGroups = byId.Values.Where(r => r.X.HasValue && r.Y.HasValue)
            .GroupBy(r => (r.X, r.Y)).Where(g => g.Select(x => x.NodeId).Distinct().Count() > 1).ToList();
        if (xyGroups.Count > 0) sameXyNotMerged = true;

        foreach (var nodeId in req.OrderedNodeIds ?? new List<string>())
        {
            if (!byId.TryGetValue(nodeId ?? "", out var row))
            {
                losses.Add(new LpdLoss(nodeId ?? "", "UNSUPPORTED", "명시 순서의 노드가 행에 없음 — 구간 분리"));
                disconnected = true;
                Flush();
                continue;
            }
            if (!row.X.HasValue || !row.Y.HasValue)
            {
                xyMissing = true;
                losses.Add(new LpdLoss(row.NodeId ?? "", "MISSING_XY",
                    "결측 XY — 임의 연결 금지, 구간 분리"));
                Flush();
                continue;
            }
            if (currentRoute.Length > 0 && !string.Equals(currentRoute, row.RouteKey, StringComparison.Ordinal))
            {
                disconnected = true;
                losses.Add(new LpdLoss(row.NodeId ?? "", "DISCONNECTED",
                    $"노선 키 변경 '{currentRoute}'→'{row.RouteKey}' — 구간 분리"));
                Flush();
            }
            currentRoute = row.RouteKey ?? "";
            chain.Add(row);

            if (!row.PhysicalOd.HasValue)
            {
                physicalUnknown = true;
                losses.Add(new LpdLoss(row.NodeId ?? "", "PHYSICAL_DATA_UNKNOWN",
                    "실제 관경 미상 — 표시폭과 분리하고 IFC/물리 데이터는 별도 확장"));
            }

            string text = style.Grammar
                .Replace("{NODE}", row.NodeId ?? "")
                .Replace("{ROUTE}", row.RouteKey ?? "")
                .Replace("{W}", row.DisplayWidth.HasValue ? row.DisplayWidth.Value.ToString("G6", CultureInfo.InvariantCulture) : "?");
            labels.Add(new LpdLabelPlan(row.NodeId ?? "", row.RouteKey ?? "", text, row.X.Value, row.Y.Value,
                "XLSX:" + req.WorkbookId + "#" + req.SheetId + "@" + req.WorkbookRevision + "/NODE:" + row.NodeId,
                row.DisplayWidth.HasValue ? "표시폭 " + row.DisplayWidth.Value.ToString("G6", CultureInfo.InvariantCulture) +
                    " · 실제 관경 " + (row.PhysicalOd.HasValue ? row.PhysicalOd.Value.ToString("G6", CultureInfo.InvariantCulture) : "UNKNOWN")
                    : "표시폭 미지정"));
        }
        Flush();

        bool ifcUnresolved = req.IfcRequested;
        if (ifcUnresolved)
            losses.Add(new LpdLoss("IFC", "IFC_EXPORT_UNRESOLVED",
                "IFC 출력은 별도 확장 미확정(원제품 IFC 생성 근거 없음) — 본 계획에 포함하지 않음"));

        steps.Add($"노선평면도생성({req.Mode}) · '{req.WorkbookId}'[{req.SheetId}] rev {req.WorkbookRevision} · 행 {rows.Count} · 명시 순서 {req.OrderedNodeIds?.Count ?? 0}.");
        steps.Add("**워크북 revision·노선 복합키 확인** 후 **명시 순서/연결 관계**로만 연결하고 좌표 근접 재연결은 하지 않음.");
        steps.Add("**결측 XY·중복 노드 충돌 시 구간 분리**(MISSING_XY/DISCONNECTED) · 같은 XY라도 node ID가 다르면 병합하지 않음.");
        steps.Add("**행 위치는 영구 ID가 아님** — node ID 없는 행은 계획에서 제외.");
        steps.Add("**표시폭과 실제 관경을 구분**하고 관경 미상은 PHYSICAL_DATA_UNKNOWN으로 명시 · IFC는 별도 확장 UNRESOLVED.");
        steps.Add($"중심선 구간 {segments.Count}건 · 라벨 {labels.Count}건 · 손실/진단 {losses.Count}건.");

        string commitState = (segments.Count + labels.Count) > 0 ? "NOT_APPLIED(create plan only)" : "NOTHING_TO_CREATE";

        var prov = new StringBuilder();
        prov.AppendLine("[G-078 노선평면도생성 PROVENANCE]");
        prov.AppendLine("display_width_distinct_from_physical_od=TRUE");
        prov.AppendLine("ifc_export=UNRESOLVED(separate_extension)");
        prov.AppendLine("no_arbitrary_connect_for_duplicate_node_or_missing_xy=TRUE");
        prov.AppendLine("row_position_not_used_as_permanent_id=TRUE");
        prov.AppendLine("same_xy_different_node_ids_not_merged=TRUE");
        prov.AppendLine("workbook_readonly_by_default=TRUE");
        prov.AppendLine("write_scope=NEW_CENTERLINE_AND_LABELS_AND_NODE_LINEAGE_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-BIM-001|TECH-EXCEL-COMPOSITE-KEY-001|TECH-PROFILE-003|AL10-T09");

        var manifest = "[LINEPLANDRAW MANIFEST]\nmode=" + req.Mode +
            "\nworkbook=" + req.WorkbookId + "\nsheet=" + req.SheetId + "\nrev=" + req.WorkbookRevision +
            "\nrows=" + rows.Count + "\nordered=" + string.Join(",", req.OrderedNodeIds ?? new List<string>()) +
            "\nsegments=" + string.Join(";", segments.Select(s => s.SegmentId + "[" + string.Join("-", s.NodeIds) + "]")) +
            "\nlabels=" + labels.Count +
            "\nphysical_unknown=" + physicalUnknown + "\nxy_missing=" + xyMissing + "\ndisconnected=" + disconnected +
            "\nsame_xy_distinct_ids=" + sameXyNotMerged +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-078 노선평면도생성 RECEIPT]\nsegments=" + segments.Count +
            "\nlabels=" + labels.Count +
            "\nnode_lineage_records=" + labels.Count +
            "\nworkbook_modified=FALSE\nworkbook_rows_deleted=0" +
            "\nifc_written=FALSE" +
            "\nwrite_scope=NEW_CENTERLINE_AND_LABELS_AND_NODE_LINEAGE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_BY_NODE_LINEAGE";

        return new LpdResult(steps, errors, segments, labels, losses,
            true, true, true, true, ifcUnresolved, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static LpdResult Refused(List<string> steps, List<string> errors, List<LpdLoss> losses) =>
        new(steps, errors, new List<LpdSegment>(), new List<LpdLabelPlan>(), losses,
            true, true, true, true, false, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}