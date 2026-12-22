using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum PlOffsetBasis { NONE, PERPENDICULAR_RIGHT }
public enum PlLeaderPolicy { NONE, MLEADER_PER_NODE }

public sealed record PlNode(string Key, double X, double Y, string Tag, string BlockName);
public sealed record PlEdge(string Key, string FromKey, string ToKey);
public sealed record PlPoint(double X, double Y);

public sealed record PlOptions(
    string LayerName, string BlockName, string TagAttribute, double Scale,
    PlOffsetBasis OffsetBasis, double OffsetDistance, string LabelTemplate, PlLeaderPolicy LeaderPolicy,
    double ElbowThresholdDeg, string ElbowBlockName, string Crs, string Unit);

public sealed record PlRequest(
    string WorkbookId, string SheetId, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<PlNode> Nodes, IReadOnlyList<PlEdge> Edges, PlOptions Options);

public sealed record PlPipeLine(string EdgeKey, string FromKey, string ToKey, IReadOnlyList<PlPoint> Points, string Layer, string EntityId);
public sealed record PlInsert(string NodeKey, string BlockName, string TagValue, double X, double Y, double Scale, string Layer, string EntityId);
public sealed record PlLabel(string NodeKey, string Text, double AnchorX, double AnchorY, string Policy, string EntityId);
public sealed record PlElbow(string NodeKey, double X, double Y, double DeflectionDeg, string BlockName, string EntityId);
public sealed record PlOmission(string Key, string Reason);

public sealed record PlResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<PlPipeLine> PipeLines, IReadOnlyList<PlInsert> Manholes, IReadOnlyList<PlLabel> Labels,
    IReadOnlyList<PlElbow> Elbows, IReadOnlyList<PlOmission> Omissions, IReadOnlyList<string> Mapping,
    bool SourceWorkbookUnchanged, bool NewOwnedObjectsOnly, bool NoConnectivityInference,
    bool CompositeKeyNoConcat, bool DuplicateNoLastWins, bool OutputAndCommitSeparated,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class PlanLayoutEngine
{
    public static PlResult Run(PlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var omissions = new List<PlOmission>();
        var mapping = new List<string>();
        var lines = new List<PlPipeLine>();
        var manholes = new List<PlInsert>();
        var labels = new List<PlLabel>();
        var elbows = new List<PlElbow>();

        var optIn = req.Options;
        var opt = optIn ?? new PlOptions("", "", "", 0, PlOffsetBasis.NONE, 0, "", PlLeaderPolicy.NONE, 0, "", "", "");
        var nodes = req.Nodes ?? new List<PlNode>();
        var edges = req.Edges ?? new List<PlEdge>();

        if (string.IsNullOrWhiteSpace(req.WorkbookId)) errors.Add("WORKBOOK_ID_REQUIRED: 활성 통합문서 명시.");
        if (string.IsNullOrWhiteSpace(req.SheetId)) errors.Add("SHEET_ID_REQUIRED: 활성 종단 시트 명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — 재대조.");
        if (optIn == null) errors.Add("SETTINGS_REQUIRED: 표현 옵션 객체 없음(레이어·블록·축척·라벨·엘보 정책).");
        if (string.IsNullOrWhiteSpace(opt.Crs)) errors.Add("UNKNOWN_CRS: 평면 좌표계 명시 없이는 기하 계획 불가(추정 금지).");
        if (string.IsNullOrWhiteSpace(opt.Unit)) errors.Add("UNIT_UNKNOWN: 단위 명시 없이는 계획 불가.");
        if (string.IsNullOrWhiteSpace(opt.LayerName)) errors.Add("LAYER_REQUIRED: 대상 레이어 명시.");
        if (string.IsNullOrWhiteSpace(opt.BlockName)) errors.Add("UNSUPPORTED_BLOCK: 맨홀 블록 미지정 — 지원 여부 확인 불가.");
        if (string.IsNullOrWhiteSpace(opt.TagAttribute)) errors.Add("TAG_ATTRIBUTE_REQUIRED: 맨홀 Tag 속성명 명시.");
        if (opt.Scale <= 0) errors.Add("INVALID_SCALE: 블록 축척 양수 명시.");
        if (opt.OffsetBasis != PlOffsetBasis.NONE && opt.OffsetDistance <= 0)
            errors.Add("INVALID_OFFSET: offset 기준 선택 시 거리 양수 명시.");
        if (opt.LeaderPolicy == PlLeaderPolicy.MLEADER_PER_NODE)
        {
            if (string.IsNullOrWhiteSpace(opt.LabelTemplate) || !opt.LabelTemplate.Contains("{tag}"))
                errors.Add("LABEL_TEMPLATE_UNSUPPORTED: 라벨 템플릿에 {tag} 필수(미지원 치환자 금지).");
            else if (opt.LabelTemplate.Replace("{tag}", "").Contains("{"))
                errors.Add("LABEL_TEMPLATE_UNSUPPORTED: 미지원 치환자 포함 — 지원 필드는 {tag}뿐.");
        }
        if (!(opt.ElbowThresholdDeg > 0 && opt.ElbowThresholdDeg <= 180))
            errors.Add("ELBOW_POLICY_UNSET: 엘보 판정 편각 임계값(0<θ≤180도) 명시.");
        else        if (string.IsNullOrWhiteSpace(opt.ElbowBlockName))
            errors.Add("UNSUPPORTED_BLOCK: 엘보 블록 미지정.");
        if (nodes.Count == 0) errors.Add("MISSING_NODE: 평면 노드 없음 — 계획 불가(호스트 시트 주입 필요).");

        var emptyNodeKeys = nodes.Count(n => string.IsNullOrWhiteSpace(n.Key));
        if (emptyNodeKeys > 0) errors.Add($"KEY_MISSING: 빈 노드 key {emptyNodeKeys}건.");
        var nodeGroups = nodes.Where(n => !string.IsNullOrWhiteSpace(n.Key)).GroupBy(n => n.Key).Where(g => g.Count() > 1).ToList();
        if (nodeGroups.Count > 0)
            errors.Add("AMBIGUOUS_KEY: 중복 노드 key " + string.Join(",", nodeGroups.Select(g => g.Key + "x" + g.Count())) + " — last-wins 금지.");
        var edgeGroups = edges.Where(e => !string.IsNullOrWhiteSpace(e.Key)).GroupBy(e => e.Key).Where(g => g.Count() > 1).ToList();
        if (edgeGroups.Count > 0)
            errors.Add("AMBIGUOUS_KEY: 중복 관로 key " + string.Join(",", edgeGroups.Select(g => g.Key + "x" + g.Count())) + " — last-wins 금지.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(CRS/단위/블록/라벨/엘보 정책·key 유일성 확인).");
            return new PlResult(steps, errors, lines, manholes, labels, elbows, omissions, mapping,
                true, true, true, true, true, true, "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        var byKey = new Dictionary<string, PlNode>();
        foreach (var n in nodes) byKey[n.Key] = n;

        int pipeIdx = 0;
        foreach (var e in edges)
        {
            if (!byKey.ContainsKey(e.FromKey)) { omissions.Add(new PlOmission("edge:" + e.Key, "MISSING_NODE(from:" + e.FromKey + ")")); continue; }
            if (!byKey.ContainsKey(e.ToKey)) { omissions.Add(new PlOmission("edge:" + e.Key, "MISSING_NODE(to:" + e.ToKey + ")")); continue; }
            var a = byKey[e.FromKey]; var b = byKey[e.ToKey];
            if (Math.Abs(a.X - b.X) < 1e-12 && Math.Abs(a.Y - b.Y) < 1e-12)
            { omissions.Add(new PlOmission("edge:" + e.Key, "ZERO_LENGTH_COINCIDENT_NODES")); continue; }
            string id = "PIPE:" + req.SheetId + ":E:" + pipeIdx.ToString("D4", CultureInfo.InvariantCulture);
            pipeIdx++;
            lines.Add(new PlPipeLine(e.Key, e.FromKey, e.ToKey, new List<PlPoint> { new PlPoint(a.X, a.Y), new PlPoint(b.X, b.Y) }, opt.LayerName, id));
            mapping.Add("edge:" + e.Key + "→" + id);
        }

        int mhIdx = 0;
        foreach (var n in nodes)
        {
            if (string.IsNullOrWhiteSpace(n.BlockName)) { omissions.Add(new PlOmission("node:" + n.Key, "UNSUPPORTED_BLOCK(node block 미지정)")); }
            string id = "MH:" + req.SheetId + ":N:" + mhIdx.ToString("D4", CultureInfo.InvariantCulture);
            mhIdx++;
            manholes.Add(new PlInsert(n.Key, string.IsNullOrWhiteSpace(n.BlockName) ? opt.BlockName : n.BlockName,
                n.Tag ?? "", n.X, n.Y, opt.Scale, opt.LayerName, id));
            mapping.Add("node:" + n.Key + "→" + id);
        }

        int lbIdx = 0;
        foreach (var n in nodes)
        {
            if (opt.LeaderPolicy == PlLeaderPolicy.NONE) break;
            double ax = n.X, ay = n.Y;
            if (opt.OffsetBasis == PlOffsetBasis.PERPENDICULAR_RIGHT)
            {
                var incident = edges.Where(e => e.FromKey == n.Key || e.ToKey == n.Key).ToList();
                if (incident.Count != 1) { omissions.Add(new PlOmission("label:" + n.Key, "OFFSET_BASIS_AMBIGUOUS(인접 관로 " + incident.Count + ")")); continue; }
                var e0 = incident[0];
                var other = byKey.ContainsKey(e0.FromKey == n.Key ? e0.ToKey : e0.FromKey) ? byKey[e0.FromKey == n.Key ? e0.ToKey : e0.FromKey] : null;
                if (other == null) { omissions.Add(new PlOmission("label:" + n.Key, "OFFSET_BASIS_AMBIGUOUS(상대 노드 결손)")); continue; }
                double dx = other.X - n.X, dy = other.Y - n.Y; double len = Math.Sqrt(dx * dx + dy * dy);
                if (len <= 0) { omissions.Add(new PlOmission("label:" + n.Key, "OFFSET_BASIS_AMBIGUOUS(영길이)")); continue; }
                ax = n.X + (dy / len) * opt.OffsetDistance;
                ay = n.Y + (-dx / len) * opt.OffsetDistance;
            }
            string id = "LBL:" + req.SheetId + ":N:" + lbIdx.ToString("D4", CultureInfo.InvariantCulture);
            lbIdx++;
            labels.Add(new PlLabel(n.Key, opt.LabelTemplate.Replace("{tag}", n.Tag ?? ""), ax, ay, opt.LeaderPolicy.ToString(), id));
            mapping.Add("label:" + n.Key + "→" + id);
        }

        int elIdx = 0;
        foreach (var n in nodes)
        {
            var incident = edges.Where(e => e.FromKey == n.Key || e.ToKey == n.Key).ToList();
            if (incident.Count <= 1) continue;
            if (incident.Count > 2) { omissions.Add(new PlOmission("elbow:" + n.Key, "ELBOW_JUNCTION_UNSUPPORTED(인접 " + incident.Count + ")")); continue; }
            double aX = 0, aY = 0, cX = 0, cY = 0; int found = 0;
            foreach (var e in incident)
            {
                string otherKey = e.FromKey == n.Key ? e.ToKey : e.FromKey;
                if (!byKey.ContainsKey(otherKey)) continue;
                var o = byKey[otherKey];
                if (found == 0) { aX = o.X; aY = o.Y; found = 1; } else { cX = o.X; cY = o.Y; found = 2; }
            }
            if (found != 2) { omissions.Add(new PlOmission("elbow:" + n.Key, "MISSING_NODE(인접)")); continue; }
            double v1x = aX - n.X, v1y = aY - n.Y, v2x = cX - n.X, v2y = cY - n.Y;
            double n1 = Math.Sqrt(v1x * v1x + v1y * v1y), n2 = Math.Sqrt(v2x * v2x + v2y * v2y);
            if (n1 <= 0 || n2 <= 0) { omissions.Add(new PlOmission("elbow:" + n.Key, "ZERO_LENGTH")); continue; }
            double cos = (v1x * v2x + v1y * v2y) / (n1 * n2);
            cos = Math.Max(-1.0, Math.Min(1.0, cos));
            double interiorDeg = Math.Acos(cos) * 180.0 / Math.PI;
            double deflection = 180.0 - interiorDeg;
            if (deflection < opt.ElbowThresholdDeg) continue;
            string id = "ELB:" + req.SheetId + ":N:" + elIdx.ToString("D4", CultureInfo.InvariantCulture);
            elIdx++;
            elbows.Add(new PlElbow(n.Key, n.X, n.Y, Math.Round(deflection, 3), opt.ElbowBlockName, id));
            mapping.Add("elbow:" + n.Key + "→" + id);
        }

        steps.Add($"관로평면도(CREATE) · 통합문서 '{req.WorkbookId}' · 시트 '{req.SheetId}' · CRS {opt.Crs} · 단위 {opt.Unit} — 명시 좌표만 사용.");
        steps.Add($"노드 {nodes.Count} → 맨홀 계획 {manholes.Count}(블록 '{opt.BlockName}'·Tag '{opt.TagAttribute}'·축척 {opt.Scale}) · 관로 PolyLine {lines.Count}/{edges.Count}.");
        steps.Add($"라벨(MLeader) {labels.Count} · 엘보 {elbows.Count}(임계 {opt.ElbowThresholdDeg:F1}도·블록 '{opt.ElbowBlockName}') · omission {omissions.Count}.");
        steps.Add($"새 소유 객체 계획만 · workbook 읽기 전용 · IFC/connectivity 자동 생성 금지 · output/commit 상태 분리 · 원제품 엘보 표현/offset/Tag 스키마 UNKNOWN(추정 금지).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-077 관로평면도 PROVENANCE]");
        sb.AppendLine("source_workbook_unchanged=TRUE");
        sb.AppendLine("new_owned_objects_only=TRUE");
        sb.AppendLine("no_connectivity_or_ifc_inference=TRUE");
        sb.AppendLine("composite_key_no_concatenation=TRUE");
        sb.AppendLine("duplicate_key_no_last_wins=TRUE");
        sb.AppendLine("output_and_commit_status_separated=TRUE");
        sb.AppendLine("offset_basis_explicit_only=TRUE");
        sb.AppendLine("elbow_junction_left_unsupported=TRUE");
        sb.AppendLine("reuse=TECH-BIM-001|TECH-CATALOG-001|TECH-EXCEL-COMPOSITE-KEY-001|TECH-HOST-001|TECH-PROFILE-003|TECH-UNIT-001");

        var manifest = "[PIPEPLAN MANIFEST]\nworkbook=" + req.WorkbookId + "\nsheet=" + req.SheetId +
            "\ncrs=" + opt.Crs + "\nunit=" + opt.Unit + "\nnodes=" + nodes.Count + "\nedges=" + edges.Count +
            "\npolylines=" + lines.Count + "\nmanholes=" + manholes.Count + "\nlabels=" + labels.Count +
            "\nelbows=" + elbows.Count + "\nomissions=" + omissions.Count;

        var receipt = "[G-077 관로평면도 RECEIPT]\ncommit_state=NOT_APPLIED(plan only)\nhost_apply=PLAN_ONLY" +
            "\nworkbook_revision=" + req.ActualRevision + "\nworkbook_unchanged=TRUE" +
            "\ncreated_scope=OWNED_NEW_ENTITIES_ONLY\nundo_scope=CREATED_ENTITIES_ONLY" +
            "\nresource_receipt=PIPE:" + lines.Count + ",MH:" + manholes.Count + ",LBL:" + labels.Count + ",ELB:" + elbows.Count +
            "\nauto_retry_on_unknown_commit=FALSE\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new PlResult(steps, errors, lines, manholes, labels, elbows, omissions, mapping,
            true, true, true, true, true, true, manifest, req.ActualRevision, sb.ToString(), receipt);
    }

}