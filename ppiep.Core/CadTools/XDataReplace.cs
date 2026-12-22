using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum XdValueKind { String, Real, Int16, Int32, Point, Layer, Binary }
public enum XdIndexMode { StoreOrdinal0, UiOrdinal1, CodeOccurrence }
public enum XdMismatchPolicy { Exclude, AtomicCancel }

public sealed record XdElement(int StoreOrdinal, int Code, string RawValue, XdValueKind Kind, bool IsStructural);
public sealed record XdObjectSnapshot(string ObjectId, string AppId, string Revision, IReadOnlyList<XdElement> Elements);
public sealed record XdReplaceTarget(string ObjectId, string AppId, int Index, XdIndexMode Mode, int ExpectedCode, XdValueKind ExpectedKind, string NewRaw);

public sealed record XdReplaceRequest(
    string Revision,
    IReadOnlyList<XdObjectSnapshot> Objects,
    IReadOnlyList<XdReplaceTarget> Targets,
    XdMismatchPolicy MismatchPolicy);

public sealed record XdReplacement(string ObjectId, string AppId, int StoreOrdinal, int Code, string OldRaw, string NewRaw);
public sealed record XdMismatch(string ObjectId, string Detail);

public sealed record XdReplaceResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<XdReplacement> Replacements,
    IReadOnlyList<XdMismatch> Mismatches,
    string Provenance,
    string Receipt);

public static class XDataReplaceEngine
{
    public static XdReplaceResult Run(XdReplaceRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: 도면 revision 명시 필수.");
        var objects = req.Objects ?? Array.Empty<XdObjectSnapshot>();
        var targets = req.Targets ?? Array.Empty<XdReplaceTarget>();
        if (objects.Count == 0) errors.Add("OBJECTS_REQUIRED: 객체 스냅샷 1건 이상(어댑터 수집).");
        if (targets.Count == 0) errors.Add("TARGETS_REQUIRED: 치환 대상 1건 이상 명시.");
        if (errors.Count > 0) return Empty(steps, errors);

        var replacements = new List<XdReplacement>();
        var mismatches = new List<XdMismatch>();
        foreach (var t in targets)
        {
            var obj = objects.FirstOrDefault(o => o.ObjectId == t.ObjectId);
            if (obj == null) { mismatches.Add(new XdMismatch(t.ObjectId, "OBJECT_MISSING: 스냅샷 부재.")); continue; }
            if (obj.AppId != t.AppId) { mismatches.Add(new XdMismatch(t.ObjectId, $"APPID_MISMATCH: '{obj.AppId}' ≠ '{t.AppId}'.")); continue; }
            if (string.IsNullOrWhiteSpace(obj.Revision)) { mismatches.Add(new XdMismatch(t.ObjectId, "REVISION_MISSING: 객체 XData 해시 부재.")); continue; }

            int ordinal;
            var elements = obj.Elements ?? Array.Empty<XdElement>();
            if (t.Mode == XdIndexMode.CodeOccurrence)
            {
                var hits = elements.Where(e => e.Code == t.ExpectedCode).ToList();
                if (t.Index < 0 || t.Index >= hits.Count)
                { mismatches.Add(new XdMismatch(t.ObjectId, $"INDEX_OUT_OF_RANGE: 코드 {t.ExpectedCode} 발생 {hits.Count}건 중 {t.Index} 부재.")); continue; }
                ordinal = hits[t.Index].StoreOrdinal;
            }
            else
            {
                ordinal = t.Mode == XdIndexMode.UiOrdinal1 ? t.Index - 1 : t.Index;
                if (ordinal < 0 || ordinal >= elements.Count)
                { mismatches.Add(new XdMismatch(t.ObjectId, $"INDEX_OUT_OF_RANGE: 저장 ordinal {ordinal} (요소 {elements.Count}건, 헤더 제외).")); continue; }
            }
            var el = elements.FirstOrDefault(e => e.StoreOrdinal == ordinal);
            if (el == null) { mismatches.Add(new XdMismatch(t.ObjectId, $"INDEX_MISSING: ordinal {ordinal} 요소 부재.")); continue; }
            if (el.IsStructural) { mismatches.Add(new XdMismatch(t.ObjectId, $"STRUCTURAL_TOKEN: ordinal {ordinal} 코드 {el.Code} 구조 토큰 편집 제외.")); continue; }
            if (el.Code != t.ExpectedCode) { mismatches.Add(new XdMismatch(t.ObjectId, $"CODE_MISMATCH: 실제 {el.Code} ≠ 예상 {t.ExpectedCode}.")); continue; }
            if (el.Kind != t.ExpectedKind) { mismatches.Add(new XdMismatch(t.ObjectId, $"KIND_MISMATCH: 실제 {el.Kind} ≠ 예상 {t.ExpectedKind}.")); continue; }
            replacements.Add(new XdReplacement(t.ObjectId, t.AppId, ordinal, el.Code, el.RawValue, t.NewRaw));
        }

        if (mismatches.Count > 0 && req.MismatchPolicy == XdMismatchPolicy.AtomicCancel)
        {
            errors.Add($"ATOMIC_CANCEL: 불일치 {mismatches.Count}건 — 전체 원자적 취소(값 교체 0건).");
            return new XdReplaceResult(steps, errors, Array.Empty<XdReplacement>(), mismatches,
                BuildProvenance(req, Array.Empty<XdReplacement>(), mismatches), BuildReceipt(req, 0, mismatches.Count, true));
        }
        steps.Add($"치환 계획 {replacements.Count}건 · 불일치 {mismatches.Count}건(정책={req.MismatchPolicy}{(req.MismatchPolicy == XdMismatchPolicy.Exclude ? " — 유효 건만 계획" : "")}).");
        steps.Add("값 교체만 — 다른 그룹/순서 불변·구조 토큰 제외·점 xyz 단일 논리값·쓰기 직전 해시 재대조(어댑터).");

        return new XdReplaceResult(steps, errors, replacements, mismatches,
            BuildProvenance(req, replacements, mismatches), BuildReceipt(req, replacements.Count, mismatches.Count, false));
    }

    private static string BuildProvenance(XdReplaceRequest req, IReadOnlyList<XdReplacement> reps, IReadOnlyList<XdMismatch> mismatches)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-199 XData수정 PROVENANCE]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"mismatch_policy={req.MismatchPolicy}");
        foreach (var o in req.Objects) sb.AppendLine($"object {o.ObjectId} app='{o.AppId}' xdata_hash={o.Revision} elements={o.Elements.Count}");
        foreach (var r in reps) sb.AppendLine($"replace {r.ObjectId} app='{r.AppId}' ordinal={r.StoreOrdinal} code={r.Code} old='{r.OldRaw}' new='{r.NewRaw}'");
        foreach (var m in mismatches) sb.AppendLine($"mismatch {m.ObjectId}: {m.Detail}");
        sb.AppendLine("index_modes=StoreOrdinal0(헤더 제외)/UiOrdinal1(-1 변환 명시)/CodeOccurrence(코드 발생 0-based)");
        sb.AppendLine("value_replace_only=TRUE");
        return sb.ToString();
    }

    private static XdReplaceResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족.");
        return new XdReplaceResult(steps, errors, Array.Empty<XdReplacement>(), Array.Empty<XdMismatch>(), "", "result=REFUSED");
    }

    private static string BuildReceipt(XdReplaceRequest req, int changed, int mismatchCount, bool cancelled)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-199 XData수정 RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"changed_targets={changed}");
        sb.AppendLine($"mismatch_count={mismatchCount}");
        sb.AppendLine($"atomic_cancelled={(cancelled ? "TRUE" : "FALSE")}");
        sb.AppendLine($"mismatch_policy={req.MismatchPolicy}");
        sb.AppendLine("header_excluded_ordinal=TRUE");
        sb.AppendLine("ui_1based_conversion_explicit=TRUE");
        sb.AppendLine("structural_token_edit=FORBIDDEN");
        sb.AppendLine("point_xyz_single_logical_value=TRUE");
        sb.AppendLine("code_type_revision_precheck=TRUE");
        sb.AppendLine("other_groups_order_unchanged=TRUE");
        sb.AppendLine("stale_hash_recheck=ADAPTER_BEFORE_WRITE");
        sb.AppendLine("audit_old_new_values=TRUE");
        return sb.ToString();
    }
}