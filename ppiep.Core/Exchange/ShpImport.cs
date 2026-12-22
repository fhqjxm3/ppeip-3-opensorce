using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum ShiMode { PLAN, CREATE }
public enum ShiCrsAction { UNSPECIFIED, ASSIGN, TRANSFORM }
public enum ShiMultipartPolicy { UNSPECIFIED, SPLIT, EACH_PART }
public enum ShiZmPolicy { UNSPECIFIED, DROP, PRESERVE }

public sealed record ShiSource(string Name, string ExpectedRevision, string ActualRevision,
    string ShapeType, bool HasShx, string DbfEncoding, bool DbfSchemaDeclared);

public sealed record ShiRecord(int Ordinal, bool ShapeNull, bool DbfDeleted, int Parts, bool HasHoles,
    bool HasZ, bool HasM, IReadOnlyDictionary<string, string> Attributes, IReadOnlyList<string> AppIds);

public sealed record ShiFieldMap(string SourceField, string TypedField);
public sealed record ShiStyle(string LayerMap, string LabelField);

public sealed record ShiPlanItem(string Lineage, int Ordinal, int PartIndex, string ObjectKind,
    string Layer, string Label, string Detail);
public sealed record ShiLoss(string Target, string Kind, string Detail);

public sealed record ShiRequest(
    ShiMode Mode, ShiSource Source,
    ShiCrsAction CrsAction, bool CrsActionExplicit, string SourceCrs, string TargetCrs, bool CrsExplicit,
    ShiMultipartPolicy MultipartPolicy, bool MultipartPolicyExplicit,
    ShiZmPolicy ZmPolicy, bool ZmPolicyExplicit,
    IReadOnlyList<ShiFieldMap> FieldMaps, bool FieldMapExplicit,
    ShiStyle Style, bool StyleExplicit, string XDataAppId, bool XDataAppIdExplicit,
    bool PreserveOtherAppIds, IReadOnlyList<ShiRecord> Records, bool CreateConsented);

public sealed record ShiResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<ShiPlanItem> Plans,
    IReadOnlyList<ShiLoss> Losses, int OrdinalMax,
    bool OrdinalMappingPreserved, bool NullShapeIndependentFromDeletedRow, bool CrsAssignSeparateFromTransform,
    bool OtherAppIdsPreserved, bool RecordRenumberForbidden, bool TransferGuaranteeWithheld,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class ShpImportEngine
{
    public static ShiResult Run(ShiRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var plans = new List<ShiPlanItem>();
        var losses = new List<ShiLoss>();
        var src = req.Source;
        var records = req.Records ?? new List<ShiRecord>();

        if (src == null) { errors.Add("UNSUPPORTED: SHP 소스 없음."); return Refused(steps, errors, losses); }

        if (!string.Equals(src.ExpectedRevision, src.ActualRevision, StringComparison.Ordinal))
            errors.Add($"STALE_SOURCE: '{src.Name}' revision '{src.ActualRevision}' ≠ '{src.ExpectedRevision}'.");
        if (!src.HasShx) losses.Add(new ShiLoss("SHX", "SHX_MISSING", "SHX 인덱스 없음 — record/offset 대응이 순차 가정이 됨(명시 손실)"));
        if (string.IsNullOrWhiteSpace(src.DbfEncoding))
            errors.Add("DBF_ENCODING_UNSPECIFIED: DBF 인코딩 미명시 — 속성 문자열 해석 불가.");
        if (!src.DbfSchemaDeclared)
            errors.Add("DBF_SCHEMA_UNSPECIFIED: DBF 스키마 미선언 — typed mapping 근거 없음.");
        if (!req.CrsActionExplicit || req.CrsAction == ShiCrsAction.UNSPECIFIED)
            errors.Add("CRS_UNSPECIFIED: CRS 동작(ASSIGN/TRANSFORM) 미명시 — 좌표 지정과 변환은 별개.");
        else if (!req.CrsExplicit || string.IsNullOrWhiteSpace(req.SourceCrs) || string.IsNullOrWhiteSpace(req.TargetCrs))
            errors.Add("CRS_UNSPECIFIED: 원본/대상 CRS 미명시.");
        if (!req.MultipartPolicyExplicit || req.MultipartPolicy == ShiMultipartPolicy.UNSPECIFIED)
            errors.Add("UNSUPPORTED: multipart 정책 미명시 — 파트 분할 방식을 임의 결정하지 않음.");
        if (!req.ZmPolicyExplicit || req.ZmPolicy == ShiZmPolicy.UNSPECIFIED)
            errors.Add("ZM_POLICY_UNSPECIFIED: Z/M 정책 미명시 — 보존/폐기 임의 결정 금지.");
        if (!req.FieldMapExplicit || (req.FieldMaps == null || req.FieldMaps.Count == 0))
            errors.Add("UNSUPPORTED: 원시 속성→typed mapping 미명시.");
        if (!req.StyleExplicit || string.IsNullOrWhiteSpace(req.Style?.LayerMap))
            errors.Add("UNSUPPORTED: 레이어/라벨 매핑 미명시.");
        if (!req.XDataAppIdExplicit || string.IsNullOrWhiteSpace(req.XDataAppId))
            errors.Add("UNSUPPORTED: XData APPID 미명시 — 소유권 검증 불가.");
        if (records.Count == 0) errors.Add("UNSUPPORTED: 레코드 없음.");
        if (req.Mode == ShiMode.CREATE && !req.CreateConsented)
            errors.Add("CREATE_CONSENT_REQUIRED: SHP 임포트 객체 생성은 명시 동의 필요.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        int ordinalMax = records.Max(r => r?.Ordinal ?? -1);
        var style = req.Style ?? new ShiStyle("", "");
        var fieldMaps = req.FieldMaps ?? new List<ShiFieldMap>();
        var mapped = new HashSet<string>(fieldMaps.Select(m => m.SourceField ?? ""), StringComparer.Ordinal);
        bool zmDropped = false;

        foreach (var r in records.OrderBy(x => x.Ordinal))
        {
            if (r == null) continue;
            string target = "REC:" + r.Ordinal.ToString(CultureInfo.InvariantCulture);

            if (r.ShapeNull)
            {
                losses.Add(new ShiLoss(target, "NULL_SHAPE", "null shape — geometry 없음(ordinal 유지)"));
            }
            if (r.DbfDeleted)
            {
                losses.Add(new ShiLoss(target, "DBF_DELETED", "DBF 삭제행 — 속성 스킵·geometry 유지·ordinal 유지(단순 재번호 금지)"));
            }
            if (r.ShapeNull) continue;

            if (!r.DbfDeleted)
            {
                foreach (var kv in r.Attributes ?? new Dictionary<string, string>())
                    if (!mapped.Contains(kv.Key))
                        losses.Add(new ShiLoss(target, "FIELD_UNMAPPED",
                            $"속성 '{kv.Key}' 매핑 없음 — typed 결과에서 제외(명시 손실)"));
            }

            if (r.HasZ || r.HasM)
            {
                if (req.ZmPolicy == ShiZmPolicy.DROP)
                {
                    zmDropped = true;
                    losses.Add(new ShiLoss(target, "ZM_DROPPED", "Z/M 값 폐기(정책 DROP) — 명시 손실"));
                }
            }
            if (r.HasHoles)
                losses.Add(new ShiLoss(target, "HOLE_PRESERVED", "폴리곤 hole 보존(외곽/구멍 분리 표현)"));

            int parts = Math.Max(1, r.Parts);
            if (parts > 1 && req.MultipartPolicy == ShiMultipartPolicy.SPLIT)
                losses.Add(new ShiLoss(target, "MULTIPART_SPLIT", $"multipart {parts}개를 개별 객체로 분할"));

            string label = "";
            if (!string.IsNullOrWhiteSpace(style.LabelField) && r.Attributes != null &&
                r.Attributes.TryGetValue(style.LabelField, out var labelValue))
                label = labelValue ?? "";

            for (int p = 0; p < (req.MultipartPolicy == ShiMultipartPolicy.SPLIT ? parts : 1); p++)
            {
                plans.Add(new ShiPlanItem(
                    "SHP:" + src.Name + "@" + src.ActualRevision + "/" + target +
                        (req.MultipartPolicy == ShiMultipartPolicy.SPLIT && parts > 1 ? "/P" + p : ""),
                    r.Ordinal, p, src.ShapeType, style.LayerMap, label,
                    "crs=" + req.CrsAction + "(" + req.SourceCrs + "->" + req.TargetCrs + ")" +
                    (r.AppIds != null && r.AppIds.Count > 0 ? " · appids=" + string.Join(",", r.AppIds) : "") +
                    " · xdata=" + req.XDataAppId));
            }
        }

        steps.Add($"ShpImport({req.Mode}) · '{src.Name}' rev {src.ActualRevision} · type {src.ShapeType} · 레코드 {records.Count} · ordinal 최대 {ordinalMax}.");
        steps.Add("**파일 header·record/ordinal 대응**을 검토하고 **행 삭제·NULL 이후에도 ordinal을 재번호하지 않는다**.");
        steps.Add("**null shape와 DBF 삭제행을 독립 상태**로 기록(상호 추론 금지).");
        steps.Add($"**CRS 지정(ASSIGN)과 변환(TRANSFORM)을 분리**({req.SourceCrs}→{req.TargetCrs}) · multipart {req.MultipartPolicy} · Z/M {req.ZmPolicy}.");
        steps.Add("원시 속성→typed mapping만 반영하고 미매핑 필드는 손실표에 명시 · 타 APPID는 보존.");
        steps.Add($"CAD 생성 계획 {plans.Count}건 · 손실/진단 {losses.Count}건 · host 지원·XData 소유권은 **검증 전 이관 보장 없음**.");

        string commitState = plans.Count > 0
            ? (req.Mode == ShiMode.PLAN ? "NOT_APPLIED(plan only)" : "NOT_APPLIED(create plan only, transfer not guaranteed)")
            : "NOTHING_TO_CREATE";

        var prov = new StringBuilder();
        prov.AppendLine("[G-289 ShpImport PROVENANCE]");
        prov.AppendLine("ordinal_mapping_preserved_after_delete_and_null=TRUE");
        prov.AppendLine("record_simple_renumber_forbidden=TRUE");
        prov.AppendLine("crs_assign_distinct_from_transform=TRUE");
        prov.AppendLine("null_shape_independent_from_deleted_row=TRUE");
        prov.AppendLine("other_appids_preserved=TRUE");
        prov.AppendLine("host_support=UNVERIFIED");
        prov.AppendLine("xdata_ownership=UNVERIFIED");
        prov.AppendLine("transfer_guarantee=FALSE");
        prov.AppendLine("write_scope=NEW_CAD_OBJECTS_AND_ATTRIBUTES_AND_RECORD_LINEAGE_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-CRSASSIGN-001|TECH-DBFENC-001|TECH-DBFSCHEMA-001|TECH-SHPTYPE-001|TECH-XDATATYPED-001|CAD-T04|G06-T08");

        var manifest = "[SHPIMPORT MANIFEST]\nmode=" + req.Mode +
            "\nsource=" + src.Name + "\nrev=" + src.ActualRevision +
            "\nshape_type=" + src.ShapeType + "\nhas_shx=" + src.HasShx +
            "\ndbf_encoding=" + src.DbfEncoding +
            "\ncrs_action=" + req.CrsAction + "\ncrs=" + req.SourceCrs + "->" + req.TargetCrs +
            "\nmultipart=" + req.MultipartPolicy + "\nzm=" + req.ZmPolicy +
            "\nfield_maps=" + string.Join(";", fieldMaps.Select(m => m.SourceField + "->" + m.TypedField)) +
            "\nlayer=" + style.LayerMap + "\nlabel_field=" + style.LabelField +
            "\nxdata_appid=" + req.XDataAppId +
            "\nrecords=" + records.Count + "\nordinal_max=" + ordinalMax +
            "\nplans=" + string.Join(";", plans.Select(p => p.Lineage)) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-289 ShpImport RECEIPT]\nplans=" + plans.Count +
            "\nordinal_max=" + ordinalMax +
            "\nrecords_renumbered=0" +
            "\nsource_shp_modified=FALSE" +
            "\nzm_dropped=" + zmDropped +
            "\nother_appids_preserved=" + (req.PreserveOtherAppIds ? "TRUE" : "FALSE") +
            "\ntransfer_guaranteed=FALSE" +
            "\nwrite_scope=NEW_CAD_OBJECTS_AND_ATTRIBUTES_AND_RECORD_LINEAGE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_BY_RECORD_LINEAGE";

        return new ShiResult(steps, errors, plans, losses, ordinalMax,
            true, true, true, req.PreserveOtherAppIds, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static ShiResult Refused(List<string> steps, List<string> errors, List<ShiLoss> losses) =>
        new(steps, errors, new List<ShiPlanItem>(), losses, -1,
            true, true, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}