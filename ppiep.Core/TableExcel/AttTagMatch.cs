using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum AttSelectionBasis { InsertionPoint, WholeGeometry, Intersection }
public enum AttBoundaryMode { Include, Exclude }
public enum AttPlanePolicy { Reject3D, ProjectToPlane }
public enum AttTagComparison { Exact, Casefold }
public enum AttMissingPolicy { Skip, Reject }
public enum AttDuplicatePolicy { Reject, KeepFirst }

public sealed record AttTagValue(string Tag, string RawValue);
public sealed record AttPoint(double X, double Y);

public sealed record AttBlockRef(
    string RefId, string DefinitionId, string BlockName,
    double InsertX, double InsertY,
    double MinX, double MinY, double MaxX, double MaxY,
    bool IsConstant, bool IsXref, bool IsLocked,
    IReadOnlyList<AttTagValue> Tags);

public sealed record AttTagMap(string SourceTag, string TargetTag);

public sealed record AttMatchRequest(
    string Revision,
    AttBlockRef Source,
    IReadOnlyList<AttBlockRef> Targets,
    IReadOnlyList<string>? ExplicitTargetIds,
    IReadOnlyList<AttPoint>? Boundary,
    AttSelectionBasis Basis,
    AttBoundaryMode BoundaryMode,
    AttPlanePolicy PlanePolicy,
    bool Has3DVariance,
    IReadOnlyList<AttTagMap> TagMap,
    AttTagComparison Comparison,
    AttMissingPolicy MissingPolicy,
    AttDuplicatePolicy DuplicatePolicy,
    bool DeleteSource);

public sealed record AttTagWrite(string TargetRefId, string TargetTag, string OldRaw, string NewRaw, string SourceRefId);
public sealed record AttExclusion(string RefId, string Reason);

public sealed record AttMatchResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<AttTagWrite> Writes,
    IReadOnlyList<AttExclusion> Excluded,
    IReadOnlyList<string> UnmatchedSources,
    IReadOnlyList<string> Collisions,
    int ActualTargets,
    bool SourceDeletionCandidate,
    string Provenance,
    string Receipt);

public static class AttTagMatchEngine
{
    private const double Tol = 1e-9;
    private static string F(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    public static AttMatchResult Run(AttMatchRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: 도면 revision 명시 필수.");
        if (req.Source == null) errors.Add("SOURCE_REQUIRED: 소스 블록 참조 필수.");
        var targets = req.Targets ?? Array.Empty<AttBlockRef>();
        bool useBoundary = req.Boundary != null && req.Boundary.Count > 0;
        bool useIds = req.ExplicitTargetIds != null && req.ExplicitTargetIds.Count > 0;
        if (!useBoundary && !useIds) errors.Add("TARGETS_REQUIRED: 대상 ID 목록 또는 폐합 경계 명시 필수.");
        if (useBoundary)
        {
            var b = req.Boundary!;
            if (b.Count < 4) errors.Add("BOUNDARY_NOT_CLOSED: 폐합 다각형 최소 3변(첫=끝 중복 포함 4점).");
            else if (Math.Abs(b[0].X - b[b.Count - 1].X) > Tol || Math.Abs(b[0].Y - b[b.Count - 1].Y) > Tol)
                errors.Add("BOUNDARY_NOT_CLOSED: 첫 점=끝 점 폐합 필수(자동 폐합 금지).");
        }
        if (req.PlanePolicy == AttPlanePolicy.Reject3D && req.Has3DVariance)
            errors.Add("BOUNDARY_3D: 3D 분산 감지 — Reject3D 정책 거절(평면 투영은 ProjectToPlane 명시).");
        var map = req.TagMap ?? Array.Empty<AttTagMap>();
        if (map.Count == 0) errors.Add("TAG_MAP_REQUIRED: 소스→대상 태그 매핑 1건 이상 명시.");
        if (req.Comparison == AttTagComparison.Casefold)
        {
            var dup = map.GroupBy(m => m.SourceTag.ToUpperInvariant()).Where(g => g.Count() > 1).ToList();
            foreach (var g in dup) errors.Add($"NORMALIZATION_COLLISION: casefold 동치 소스 태그 '{g.Key}' 복수 매핑(비교 키 충돌).");
        }
        if (errors.Count > 0) return Empty(steps, errors);

        var source = req.Source!;
        var selected = new List<AttBlockRef>();
        foreach (var t in targets)
        {
            bool hit;
            if (useIds) hit = req.ExplicitTargetIds!.Contains(t.RefId);
            else
            {
                bool inside = req.Basis switch
                {
                    AttSelectionBasis.InsertionPoint => PointInPolygon(req.Boundary!, t.InsertX, t.InsertY),
                    AttSelectionBasis.WholeGeometry =>
                        PointInPolygon(req.Boundary!, t.MinX, t.MinY) && PointInPolygon(req.Boundary!, t.MaxX, t.MinY)
                        && PointInPolygon(req.Boundary!, t.MaxX, t.MaxY) && PointInPolygon(req.Boundary!, t.MinX, t.MaxY),
                    _ => RectIntersectsPolygon(req.Boundary!, t.MinX, t.MinY, t.MaxX, t.MaxY),
                };
                hit = req.BoundaryMode == AttBoundaryMode.Include ? inside : !inside;
            }
            if (hit) selected.Add(t);
        }
        steps.Add($"대상 선택 {selected.Count}건(기준={req.Basis} 모드={req.BoundaryMode} 원천={(useIds ? "ID" : "경계")}).");

        var excluded = new List<AttExclusion>();
        var writable = new List<AttBlockRef>();
        foreach (var t in selected)
        {
            if (t.RefId == source.RefId) { excluded.Add(new AttExclusion(t.RefId, "SELF_TARGET: 소스=대상 동일 참조 쓰기 제외.")); continue; }
            if (t.IsConstant) { excluded.Add(new AttExclusion(t.RefId, "CONSTANT: 상수 속성 블록 쓰기 제외.")); continue; }
            if (t.IsXref) { excluded.Add(new AttExclusion(t.RefId, "XREF: 외부참조 쓰기 제외.")); continue; }
            if (t.IsLocked) { excluded.Add(new AttExclusion(t.RefId, "LOCKED: 잠금 대상 쓰기 제외.")); continue; }
            writable.Add(t);
        }

        var writes = new List<AttTagWrite>();
        var collisions = new List<string>();
        var unmatched = new List<string>();
        var matchedTargets = new HashSet<string>(StringComparer.Ordinal);
        string Key(string s) => req.Comparison == AttTagComparison.Casefold ? s.ToUpperInvariant() : s;
        foreach (var m in map)
        {
            var srcTag = source.Tags.FirstOrDefault(t => Key(t.Tag) == Key(m.SourceTag));
            if (srcTag == null) { unmatched.Add($"{m.SourceTag}(소스 태그 부재)"); continue; }
            foreach (var t in writable)
            {
                var tgtTag = t.Tags.FirstOrDefault(x => Key(x.Tag) == Key(m.TargetTag));
                if (tgtTag == null)
                {
                    if (req.MissingPolicy == AttMissingPolicy.Reject) errors.Add($"MISSING_TAG: 대상 {t.RefId} 태그 '{m.TargetTag}' 부재(Reject 정책).");
                    else excluded.Add(new AttExclusion(t.RefId, $"MISSING_TAG_SKIP: '{m.TargetTag}' 부재 — 건너뜀(Skip)."));
                    continue;
                }
                if (!matchedTargets.Add(t.RefId + "|" + tgtTag.Tag))
                {
                    string c = $"DUPLICATE_MATCH: 대상 {t.RefId} 태그 '{tgtTag.Tag}' 복수 소스 매칭.";
                    if (req.DuplicatePolicy == AttDuplicatePolicy.Reject) { collisions.Add(c); errors.Add(c); }
                    else { collisions.Add(c + " KeepFirst(소스 순서 첫 값 유지)."); }
                    continue;
                }
                writes.Add(new AttTagWrite(t.RefId, tgtTag.Tag, tgtTag.RawValue, srcTag.RawValue, source.RefId));
            }
        }
        if (errors.Count > 0) return Empty(steps, errors);

        int actualTargets = writes.Select(w => w.TargetRefId).Distinct().Count();
        bool deletion = req.DeleteSource && errors.Count == 0 && actualTargets >= 1;
        steps.Add($"쓰기 계획 {writes.Count}건 · 실대상 {actualTargets} · 제외 {excluded.Count} · 미매칭 소스 {unmatched.Count} · 충돌 {collisions.Count}.");
        steps.Add($"원본 삭제 후보={(deletion ? "TRUE" : "FALSE")} (delete_source={req.DeleteSource}·전건 성공+실대상≥1 조건·0건 삭제 금지).");
        steps.Add("실패 복구=호스트 트랜잭션 abort(원본/변경 대상 복구·성공 단정 없음). 정의/비대상 참조 유지.");

        return new AttMatchResult(steps, errors, writes, excluded, unmatched, collisions, actualTargets, deletion,
            BuildProvenance(req, writes, excluded), BuildReceipt(req, writes.Count, actualTargets, deletion));
    }

    private static bool PointInPolygon(IReadOnlyList<AttPoint> poly, double x, double y)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            double xi = poly[i].X, yi = poly[i].Y, xj = poly[j].X, yj = poly[j].Y;
            if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
        }
        return inside;
    }

    private static bool RectIntersectsPolygon(IReadOnlyList<AttPoint> poly, double minX, double minY, double maxX, double maxY)
    {
        if (PointInPolygon(poly, minX, minY) || PointInPolygon(poly, maxX, maxY)) return true;
        foreach (var p in poly)
            if (p.X >= minX - Tol && p.X <= maxX + Tol && p.Y >= minY - Tol && p.Y <= maxY + Tol) return true;
        var rect = new[] { (minX, minY), (maxX, minY), (maxX, maxY), (minX, maxY), (minX, minY) };
        for (int i = 0; i < poly.Count - 1; i++)
            for (int j = 0; j < 4; j++)
                if (SegmentsIntersect(poly[i].X, poly[i].Y, poly[i + 1].X, poly[i + 1].Y,
                    rect[j].Item1, rect[j].Item2, rect[j + 1].Item1, rect[j + 1].Item2)) return true;
        return false;
    }

    private static bool SegmentsIntersect(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        double d1 = Cross(cx, cy, dx, dy, ax, ay), d2 = Cross(cx, cy, dx, dy, bx, by);
        double d3 = Cross(ax, ay, bx, by, cx, cy), d4 = Cross(ax, ay, bx, by, dx, dy);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static double Cross(double ax, double ay, double bx, double by, double px, double py)
        => (bx - ax) * (py - ay) - (by - ay) * (px - ax);

    private static string BuildProvenance(AttMatchRequest req, IReadOnlyList<AttTagWrite> writes, IReadOnlyList<AttExclusion> excluded)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-187 블록속성매치 PROVENANCE]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"source_ref={req.Source.RefId} source_def={req.Source.DefinitionId} (참조ID≠정의ID≠TAG명)");
        foreach (var t in req.Source.Tags) sb.AppendLine($"source_tag '{t.Tag}' raw='{t.RawValue}'");
        foreach (var m in req.TagMap) sb.AppendLine($"map {m.SourceTag} -> {m.TargetTag}");
        foreach (var w in writes) sb.AppendLine($"write target={w.TargetRefId} tag='{w.TargetTag}' old='{w.OldRaw}' new='{w.NewRaw}' from={w.SourceRefId}");
        foreach (var ex in excluded) sb.AppendLine($"excluded {ex.RefId}: {ex.Reason}");
        sb.AppendLine($"comparison={req.Comparison} (정규화는 비교 키만·원시 보존)");
        sb.AppendLine("retained_raw=TRUE");
        return sb.ToString();
    }

    private static AttMatchResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족.");
        return new AttMatchResult(steps, errors, Array.Empty<AttTagWrite>(), Array.Empty<AttExclusion>(),
            Array.Empty<string>(), Array.Empty<string>(), 0, false, "", "result=REFUSED");
    }

    private static string BuildReceipt(AttMatchRequest req, int writeCount, int actualTargets, bool deletion)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-187 블록속성매치 RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"source_ref={req.Source.RefId}");
        sb.AppendLine($"writes={writeCount} actual_targets={actualTargets}");
        sb.AppendLine($"basis={req.Basis} boundary_mode={req.BoundaryMode} plane={req.PlanePolicy}");
        sb.AppendLine($"comparison={req.Comparison} missing={req.MissingPolicy} duplicate={req.DuplicatePolicy}");
        sb.AppendLine($"delete_source_mode={req.DeleteSource}");
        sb.AppendLine($"source_deletion_candidate={(deletion ? "TRUE" : "FALSE")}");
        sb.AppendLine("zero_update_delete=FORBIDDEN");
        sb.AppendLine("all_success_required_for_delete=TRUE");
        sb.AppendLine("definition_and_nontarget_preserved=TRUE");
        sb.AppendLine("constant_xref_locked_self_excluded=TRUE");
        sb.AppendLine("normalization_collision_reported=TRUE");
        sb.AppendLine("raw_preserved_casefold_key_only=TRUE");
        sb.AppendLine("failure_restore=HOST_TRANSACTION_ABORT (성공 단정 없음)");
        return sb.ToString();
    }
}