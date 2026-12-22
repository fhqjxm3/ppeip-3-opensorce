using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CtMode { DELETE, TRIM }
public enum CtPredicate { INSIDE_ONLY, CROSSING, OUTSIDE_ONLY }
public enum CtMetadataPolicy { KEEP_XDATA, DROP_XDATA }
public enum CtClass { INSIDE, OUTSIDE, CROSSING }
public enum CtKind { LINE, POLYLINE, ARC, TEXT, BLOCK }

public sealed record CtTarget(string Handle, CtKind Kind, IReadOnlyList<OdrPoint> Vertices,
    bool Locked, bool HasXData, bool IsBoundary);

public sealed record CtTargetResult(string Handle, CtClass Class, string Action, int FragmentCount, string Note);
public sealed record CtLoss(string Kind, string Detail);

public sealed record CtRequest(
    string ExpectedRevision, string ActualRevision,
    IReadOnlyList<OdrPoint> Boundary, bool BoundaryClosed,
    IReadOnlyList<CtTarget> Targets, CtMode Mode, CtPredicate Predicate, CtMetadataPolicy MetadataPolicy,
    bool BoundaryExplicitlyTargeted);

public sealed record CtResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<CtTargetResult> Results,
    IReadOnlyList<string> RemovedRefs, IReadOnlyList<string> RemainingRefs, IReadOnlyList<CtLoss> Loss,
    int FragmentCount, bool BoundaryExcluded, bool LockedNoDefaultSkip, bool AtomicBatch,
    string Manifest, string Provenance, string Receipt);

public static class ClipTrimEngine
{
    public static CtResult Run(CtRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var results = new List<CtTargetResult>();
        var removed = new List<string>();
        var remaining = new List<string>();
        var loss = new List<CtLoss>();
        var boundary = req.Boundary ?? new List<OdrPoint>();
        var targets = req.Targets ?? new List<CtTarget>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (boundary.Count < 3 || !req.BoundaryClosed)
            errors.Add("BOUNDARY_NOT_CLOSED: 경계 폴리선이 닫힌 3점 이상이 아님 — 클립 영역 정의 불가.");
        if (targets.Count == 0) errors.Add("UNSUPPORTED: 대상 객체 없음.");

        var boundaryTargets = targets.Where(t => t.IsBoundary).ToList();
        if (boundaryTargets.Count > 0 && !req.BoundaryExplicitlyTargeted)
            errors.Add("BOUNDARY_EXCLUDED: 경계 객체가 대상에 포함됨 — boundary는 기본 제외(명시 허용 필요).");

        var locked = targets.Where(t => t.Locked).ToList();
        if (locked.Count > 0)
            errors.Add($"LOCKED_TARGET: 잠긴 객체 {locked.Count}건 포함 — 기본 skip 없이 배치 전체 거절(부분 적용 금지).");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·경계·boundary 제외·잠금 확인).");
            return Refused(steps, errors, results, removed, remaining, loss);
        }

        int fragments = 0;
        foreach (var t in targets)
        {
            if (t.IsBoundary && req.BoundaryExplicitlyTargeted)
            {
                results.Add(new CtTargetResult(t.Handle, CtClass.INSIDE, "BOUNDARY_TARGET_ALLOWED", 0,
                    "boundary가 명시적으로 대상에 포함됨(경계 변경은 별도 정책)"));
                remaining.Add(t.Handle);
                continue;
            }
            var cls = Classify(boundary, t.Vertices ?? new List<OdrPoint>());
            bool selected = req.Predicate switch
            {
                CtPredicate.INSIDE_ONLY => cls == CtClass.INSIDE,
                CtPredicate.CROSSING => cls == CtClass.CROSSING,
                _ => cls == CtClass.OUTSIDE,
            };

            if (!selected)
            {
                results.Add(new CtTargetResult(t.Handle, cls, "UNCHANGED", 0, $"분류 {cls} — predicate {req.Predicate} 대상 아님"));
                remaining.Add(t.Handle);
                continue;
            }

            if (req.MetadataPolicy == CtMetadataPolicy.DROP_XDATA && t.HasXData)
                loss.Add(new CtLoss("XDATA_DROPPED", $"'{t.Handle}'의 XData가 metadata 정책 DROP_XDATA로 소실"));

            if (req.Mode == CtMode.DELETE)
            {
                results.Add(new CtTargetResult(t.Handle, cls, "DELETED", 0,
                    cls == CtClass.CROSSING ? "교차 객체 전체 삭제(predicate 대상) — 조각 보존 없음" : "내부 객체 삭제"));
                removed.Add(t.Handle);
            }
            else
            {
                int frag = cls == CtClass.CROSSING ? 1 : 0;
                fragments += frag;
                results.Add(new CtTargetResult(t.Handle, cls, cls == CtClass.CROSSING ? "TRIMMED_WITH_FRAGMENT" : "TRIMMED", frag,
                    cls == CtClass.CROSSING
                        ? "교차 객체 — 외부 조각 계획(정확한 교차점 산출은 UNKNOWN, 추정 절단 금지)"
                        : "내부 부분 제거(잔여 없음)"));
                if (frag > 0) remaining.Add(t.Handle + "#frag" + frag.ToString(CultureInfo.InvariantCulture));
            }
        }

        steps.Add($"ClipTrim({req.Mode}) · 경계 정점 {boundary.Count} · 대상 {targets.Count} · predicate {req.Predicate} · metadata {req.MetadataPolicy}.");
        steps.Add($"삭제 {removed.Count} · 잔여 {remaining.Count} · 조각 {fragments} · loss {loss.Count}.");
        steps.Add("boundary는 기본 제외(명시 허용 없으면 거절) · 잠금 객체는 기본 skip 없이 배치 전체 거절(원자성).");
        steps.Add("정확한 교차 절단점·조각 형상 생성은 UNKNOWN(추정 절단 금지) · commit은 receipt 기반.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-131 ClipTrim PROVENANCE]");
        prov.AppendLine("boundary_excluded_by_default=TRUE");
        prov.AppendLine("no_default_lock_skip_atomic_batch=TRUE");
        prov.AppendLine("selected_refs_and_fragments_only=TRUE");
        prov.AppendLine("metadata_policy_explicit=TRUE");
        prov.AppendLine("reuse=TECH-BOUNDARYTRIM-001|TECH-GEO-001|TECH-HOST-001|TECH-XDATATYPED-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-131.md 로컬 미존재)");

        var manifest = "[CLIPTRIM MANIFEST]\nmode=" + req.Mode + "\npredicate=" + req.Predicate +
            "\nmetadata=" + req.MetadataPolicy + "\nboundary_vertices=" + boundary.Count +
            "\ntargets=" + targets.Count + "\nremoved=" + removed.Count + "\nremaining=" + remaining.Count +
            "\nfragments=" + fragments + "\nloss=" + loss.Count;

        var receipt = "[G-131 ClipTrim RECEIPT]\nremoved_refs=" + removed.Count + "\nremaining_refs=" + remaining.Count +
            "\nfragments=" + fragments +
            "\nwrite_scope=SELECTED_REFS_AND_FRAGMENTS_ONLY\nboundary_unchanged=" + (req.BoundaryExplicitlyTargeted ? "FALSE(명시 대상)" : "TRUE") +
            "\nlocked_skip=FALSE(원자 배치)\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=RECEIPT_BASED_ONLY_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_APPLY";

        return new CtResult(steps, errors, results, removed, remaining, loss, fragments, true, true, true,
            manifest, prov.ToString(), receipt);
    }

    private static CtResult Refused(List<string> steps, List<string> errors, List<CtTargetResult> results,
        List<string> removed, List<string> remaining, List<CtLoss> loss) =>
        new(steps, errors, results, removed, remaining, loss, 0, true, true, true,
            "", "result=REFUSED no_change=TRUE", "");

    private static CtClass Classify(IReadOnlyList<OdrPoint> boundary, IReadOnlyList<OdrPoint> pts)
    {
        if (pts.Count == 0) return CtClass.OUTSIDE;
        bool anyIn = false, anyOut = false;
        foreach (var p in pts)
        {
            if (PointInPolygon(boundary, p)) anyIn = true; else anyOut = true;
            if (anyIn && anyOut) return CtClass.CROSSING;
        }
        return anyIn ? CtClass.INSIDE : CtClass.OUTSIDE;
    }

    private static bool PointInPolygon(IReadOnlyList<OdrPoint> poly, OdrPoint p)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            bool intersect = ((poly[i].Y > p.Y) != (poly[j].Y > p.Y)) &&
                (p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / ((poly[j].Y - poly[i].Y) + 1e-18) + poly[i].X);
            if (intersect) inside = !inside;
        }
        return inside;
    }
}