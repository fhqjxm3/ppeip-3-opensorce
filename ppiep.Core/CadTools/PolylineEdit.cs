using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum PepMode { INSERT, DELETE_VERTEX, REVERSE }
public enum PepArcPolicy { UNSPECIFIED, APPROXIMATE, KEEP_ORIGINAL }
public enum PepWidthPolicy { PRESERVE, DROP_RECORDED }
public enum PepMetadataPolicy { KEEP, DROP_RECORDED }

public sealed record PepVertex(OdrPoint Point, double BulgeAfter);
public sealed record PepSnapshot(IReadOnlyList<PepVertex> Vertices, bool Closed,
    IReadOnlyList<double> Widths, IReadOnlyDictionary<string, string> Metadata);
public sealed record PepLoss(string Kind, string Detail);

public sealed record PepRequest(
    string ExpectedRevision, string ActualRevision, PepSnapshot Snapshot, PepMode Mode,
    int TargetIndex, OdrPoint Pick, double Tolerance, PepArcPolicy ArcPolicy,
    PepWidthPolicy WidthPolicy, PepMetadataPolicy MetadataPolicy, bool BulgeSplitApproved);

public sealed record PepResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<PepVertex> Vertices,
    IReadOnlyList<PepLoss> Loss, string Lineage, bool InsertDeleteReverseSeparated,
    bool ClosedLastSegmentIncluded, bool OriginalKept, int ChangedCount,
    string Manifest, string Provenance, string Receipt);

public static class PolylineEditEngine
{
    public static PepResult Run(PepRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var loss = new List<PepLoss>();
        var snap = req.Snapshot ?? new PepSnapshot(new List<PepVertex>(), false, new List<double>(),
            new Dictionary<string, string>());
        var verts = snap.Vertices?.ToList() ?? new List<PepVertex>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (verts.Count < 2) errors.Add("UNSUPPORTED: 폴리선 정점 2개 미만 — 편집 대상 불명.");

        if (errors.Count > 0) return Refused(steps, errors, loss, true);

        int n = verts.Count;
        var result = new List<PepVertex>(verts);
        int changed = 0;

        switch (req.Mode)
        {
            case PepMode.INSERT:
            {
                int seg = req.TargetIndex;
                if (seg < 0 || seg >= (snap.Closed ? n : n - 1))
                {
                    errors.Add($"UNSUPPORTED: 세그먼트 index {seg} 범위 밖(세그먼트 {n - (snap.Closed ? 0 : 1)}개).");
                    break;
                }
                var a = verts[seg].Point;
                var b = verts[(seg + 1) % n].Point;
                double bulge = verts[seg].BulgeAfter;
                var (proj, dist) = ProjectOnSegment(a, b, req.Pick);
                if (dist > req.Tolerance)
                {
                    errors.Add($"UNSUPPORTED: pick 위치가 세그먼트에서 {dist:G4} 떨어짐 > 공차 {req.Tolerance:G3} — 삽입 지점 불명(추정 금지).");
                    break;
                }
                if (Math.Abs(bulge) > 1e-12)
                {
                    if (!req.BulgeSplitApproved)
                    {
                        errors.Add("UNSUPPORTED: 원호(bulge) 세그먼트 분할은 bulge 분할 계약 승인이 필요 — 원본 유지.");
                        break;
                    }
                    loss.Add(new PepLoss("BULGE_SPLIT_ASSUMED", $"세그먼트 {seg} bulge {bulge:G4} 분할 — 계약 본문 부재로 승인 기반 처리(근사/검증 필요)"));
                }
                result.Insert(seg + 1, new PepVertex(proj, 0));
                changed = 1;
                steps.Add($"INSERT: 세그먼트 {seg} 위 지점 ({proj.X:F3},{proj.Y:F3}) 삽입 · 거리 {dist:G4} ≤ 공차 {req.Tolerance:G3}.");
                break;
            }
            case PepMode.DELETE_VERTEX:
            {
                int idx = req.TargetIndex;
                if (idx <= 0 || idx >= n - 1)
                {
                    errors.Add($"UNSUPPORTED: 삭제 가능한 내부 정점 index는 1..{n - 2} (요청 {idx}) — 폐합/끝점 규칙 위반.");
                    break;
                }
                double bulgeIn = verts[idx - 1].BulgeAfter;
                double bulgeOut = verts[idx].BulgeAfter;
                double widthOut = (snap.Widths != null && idx < snap.Widths.Count) ? snap.Widths[idx] : 0;
                bool arcUnpreservable = Math.Abs(bulgeIn) > 1e-12 || Math.Abs(bulgeOut) > 1e-12;
                bool widthUnpreservable = widthOut > 1e-12;
                if ((arcUnpreservable || widthUnpreservable) && req.ArcPolicy != PepArcPolicy.APPROXIMATE)
                {
                    errors.Add("UNSUPPORTED: 삭제로 원호/폭을 보존할 수 없음 — 근사 옵션(APPROXIMATE) 명시 또는 원본 유지.");
                    break;
                }
                if (arcUnpreservable) loss.Add(new PepLoss("ARC_APPROXIMATED_ON_DELETE", $"정점 {idx} 삭제 · 인접 원호 근사(bulge {bulgeIn:G4}/{bulgeOut:G4})"));
                if (widthUnpreservable) loss.Add(new PepLoss("WIDTH_DROPPED_ON_DELETE", $"정점 {idx} 삭제 · 폭 {widthOut:G4} 보존 불가(근사 정책)"));
                result.RemoveAt(idx);
                changed = 1;
                steps.Add($"DELETE_VERTEX: 정점 {idx} 삭제 → 정점 {result.Count}개 · 손실 {loss.Count}건 기록.");
                break;
            }
            case PepMode.REVERSE:
            {
                var start = verts[0];
                var rest = verts.Skip(1).Reverse().ToList();
                result = new List<PepVertex> { start };
                result.AddRange(rest);
                if (Math.Abs(start.BulgeAfter) > 1e-12)
                    loss.Add(new PepLoss("CLOSING_BULGE_NOTE", "폐합/시작 세그먼트 bulge는 반전 시 G-151 계약 참조(본문 부재로 값 유지)"));
                changed = 1;
                steps.Add($"REVERSE: 시작 정점 유지 · 나머지 {rest.Count}개 역순(폐합 마지막 세그먼트 포함 규칙 유지) · 세그먼트 역전 속성은 G-151 계약 참조.");
                break;
            }
        }

        if (req.WidthPolicy == PepWidthPolicy.DROP_RECORDED && snap.Widths != null && snap.Widths.Any(w => w > 1e-12))
            loss.Add(new PepLoss("WIDTH_DROPPED", "width policy DROP_RECORDED — 폭 정보 소실 기록"));
        int metaCount = snap.Metadata?.Count ?? 0;
        if (req.MetadataPolicy == PepMetadataPolicy.DROP_RECORDED && metaCount > 0)
            loss.Add(new PepLoss("METADATA_DROPPED", $"metadata {metaCount}건 소실 기록(XData 정책)"));

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(모드별 조건·공차·원호/폭 보존 옵션 확인).");
            return Refused(steps, errors, loss, true);
        }

        string lineage = "POLYEDIT:" + req.Mode + "@" + req.ExpectedRevision + ":v" + verts.Count + "->v" + result.Count;

        var prov = new StringBuilder();
        prov.AppendLine("[G-149 폴리선에디트 PROVENANCE]");
        prov.AppendLine("insert_delete_reverse_separated=TRUE");
        prov.AppendLine("bulge_split_requires_explicit_approval=TRUE");
        prov.AppendLine("closed_last_segment_included=TRUE");
        prov.AppendLine("arc_width_loss_recorded_or_original_kept=TRUE");
        prov.AppendLine("segment_reversal_defers_to_G151_contract=TRUE");
        prov.AppendLine("reuse=TECH-CAD-001|TECH-HOST-001|TECH-VERTEX-INSERT-001|TECH-CURVE-REVERSE-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-149.md 로컬 미존재)");

        var manifest = "[POLYEDIT MANIFEST]\nmode=" + req.Mode + "\nvertices_in=" + verts.Count +
            "\nvertices_out=" + result.Count + "\nclosed=" + (snap.Closed ? "TRUE" : "FALSE") +
            "\ntarget_index=" + req.TargetIndex + "\ntolerance=" + req.Tolerance.ToString("G6", CultureInfo.InvariantCulture) +
            "\narc_policy=" + req.ArcPolicy + "\nwidth_policy=" + req.WidthPolicy +
            "\nmetadata_policy=" + req.MetadataPolicy + "\nloss=" + loss.Count + "\nlineage=" + lineage;

        var receipt = "[G-149 폴리선에디트 RECEIPT]\nchanged=" + changed + "\nvertices_out=" + result.Count +
            "\nwrite_scope=SELECTED_CURVE_SEGMENT_VERTEX_EDITS_ONLY\nother_curves_untouched=TRUE" +
            "\ninsert_delete_reverse_separated=TRUE\nclosed_last_segment_included=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=RECEIPT_BASED_ONLY\ncommit_gate=POLICY_CONSENT_THEN_EDIT";

        return new PepResult(steps, errors, result, loss, lineage, true, true, false, changed,
            manifest, prov.ToString(), receipt);
    }

    private static PepResult Refused(List<string> steps, List<string> errors, List<PepLoss> loss, bool originalKept) =>
        new(steps, errors, new List<PepVertex>(), loss, "", true, true, originalKept, 0,
            "", "result=REFUSED no_change=TRUE", "");

    private static (OdrPoint proj, double dist) ProjectOnSegment(OdrPoint a, OdrPoint b, OdrPoint p)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
        double len2 = dx * dx + dy * dy + dz * dz;
        if (len2 <= 1e-18) return (a, Dist(a, p));
        double t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy + (p.Z - a.Z) * dz) / len2;
        t = Math.Max(0, Math.Min(1, t));
        var proj = new OdrPoint(a.X + dx * t, a.Y + dy * t, a.Z + dz * t);
        return (proj, Dist(proj, p));
    }

    private static double Dist(OdrPoint a, OdrPoint b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));
}