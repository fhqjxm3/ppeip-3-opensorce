using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record RebarRawDim(string Role, string RawText, double? Value, string Unit);
public sealed record RebarCatalogRef(string CatalogId, string RowId, string ValidationState, double? UnitWeightKgPerM, string Provenance);

public sealed record RebarRequest(
    string Revision,
    string BarNo,
    string Kind,
    string DiameterRaw,
    double? DiameterMm,
    string EnteredLengthRaw,
    double? EnteredLengthM,
    string LengthUnitDeclared,
    int? Count,
    IReadOnlyList<RebarRawDim> Dims,
    bool TotalRequested,
    RebarCatalogRef? Catalog,
    double? CodeRequiredLengthM,
    double? SpliceM,
    double? AnchorM);

public sealed record RebarRow(IReadOnlyList<string> Header, IReadOnlyList<string> Cells);

public sealed record RebarResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    RebarRow? Row,
    double? TotalLengthM,
    double? TotalWeightKg,
    string Provenance,
    string Receipt);

public static class RebarBbsEngine
{
    private static readonly HashSet<string> Roles = new(StringComparer.OrdinalIgnoreCase) { "r", "a", "b", "c", "j" };
    private static string F(double d) => d.ToString("R", CultureInfo.InvariantCulture);
    private static bool Finite(double d) => !double.IsNaN(d) && !double.IsInfinity(d);

    public static RebarResult Run(RebarRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: 표 revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.BarNo)) errors.Add("BARNO_REQUIRED: 철근 번호 명시.");
        if (req.Count == null || req.Count <= 0) errors.Add("INVALID_COUNT: 개수 양의 정수 명시 필수(결측/0/음수 거절).");
        if (req.EnteredLengthM == null || !Finite(req.EnteredLengthM.Value) || req.EnteredLengthM <= 0)
            errors.Add("LENGTH_INVALID: 입력 길이 양수 명시(결측 거절·0과 결측 분리).");
        if (!string.Equals(req.LengthUnitDeclared?.Trim(), "m", StringComparison.OrdinalIgnoreCase))
            errors.Add("UNIT_UNKNOWN: 입력 길이 단위 m 선언 필수(타 단위 환산 미승인).");
        if (req.DiameterMm != null && (!Finite(req.DiameterMm.Value) || req.DiameterMm <= 0))
            errors.Add("DIAMETER_INVALID: 직경 양수 또는 결측(원문만 보존).");
        var dims = req.Dims ?? Array.Empty<RebarRawDim>();
        foreach (var d in dims)
        {
            if (!Roles.Contains(d.Role ?? "")) errors.Add($"UNKNOWN_DIMENSION_ROLE: 치수 역할 '{d.Role}' 미지원(r/a/b/c/j만).");
            if (d.Value != null && string.IsNullOrWhiteSpace(d.Unit))
                errors.Add($"UNIT_UNKNOWN: 치수 {d.Role} 단위 미확인 — 계산 제외(값 보존).");
            if (d.Value != null && !Finite(d.Value.Value))
                errors.Add($"NONFINITE: 치수 {d.Role} 비유한 값.");
        }
        if (req.SpliceM is > 0 && req.AnchorM is > 0)
            errors.Add("SPLICE_ANCHOR_DOUBLE_ADD: 이음+정착 동시 양수 가산 금지(별도 승인 필요 — 자동 합산 없음).");
        bool weightRequested = req.TotalRequested && req.Catalog != null;
        if (weightRequested)
        {
            if (req.Catalog!.ValidationState != "VERIFIED")
                errors.Add("UNVERIFIED_CATALOG: 단중 미검증 — kg 산출 금지(공식 자료 미확보·이론 단중 자동 추정 금지).");
            else if (req.Catalog.UnitWeightKgPerM == null || req.Catalog.UnitWeightKgPerM <= 0 || string.IsNullOrWhiteSpace(req.Catalog.Provenance))
                errors.Add("UNVERIFIED_CATALOG: 단중 값/명시 출처 부재 — kg 산출 금지.");
        }
        if (errors.Count > 0) return Empty(steps, errors);

        int count = req.Count!.Value;
        double len = req.EnteredLengthM!.Value;
        steps.Add($"번호 {req.BarNo} · 종류 {req.Kind} · 직경 원문 '{req.DiameterRaw}' · 입력 길이 {F(len)} m(원문 '{req.EnteredLengthRaw}') · 개수 {count} 검증.");

        var usable = dims.Where(d => d.Value != null && !string.IsNullOrWhiteSpace(d.Unit)).ToList();
        var excluded = dims.Where(d => d.Value != null && string.IsNullOrWhiteSpace(d.Unit)).ToList();
        steps.Add($"치수 {dims.Count}건 중 단위 확인 {usable.Count}건 계산 대상·단위 미확인 {excluded.Count}건 제외(값/원문 보존).");

        double? totalLen = null;
        double? totalKg = null;
        if (req.TotalRequested)
        {
            totalLen = count * len;
            steps.Add($"합계 프로필 활성: n×L = {count}×{F(len)} = {F(totalLen.Value)} m (입력 길이 기준 — 가공/규정 길이 미혼합).");
            if (req.Catalog != null && req.Catalog.ValidationState == "VERIFIED" && req.Catalog.UnitWeightKgPerM > 0)
            {
                totalKg = totalLen.Value * req.Catalog.UnitWeightKgPerM.Value;
                steps.Add($"단중 VERIFIED({F(req.Catalog.UnitWeightKgPerM.Value)} kg/m, 출처 '{req.Catalog.Provenance}') → 총중량 {F(totalKg.Value)} kg (lookup 값 — 이론 단중 아님).");
            }
            else steps.Add("단중 미확보/미검증 — kg 금지(산출 없음).");
        }
        else steps.Add("합계 미요청 — n×L 미산출(별도 프로필 승인 필요).");

        if (req.CodeRequiredLengthM != null) steps.Add($"규정 요구 길이 {F(req.CodeRequiredLengthM.Value)} m — 별도 필드(입력/가공 길이와 혼합 금지).");
        if (req.SpliceM is > 0) steps.Add($"이음 {F(req.SpliceM.Value)} m 별도(정착 동시 가산 없음).");
        if (req.AnchorM is > 0) steps.Add($"정착 {F(req.AnchorM.Value)} m 별도(이음 동시 가산 없음).");

        var header = new List<string> { "번호", "종류", "직경(mm)", "길이(m)", "개수" };
        var cells = new List<string> { req.BarNo, req.Kind, req.DiameterMm?.ToString("0.##", CultureInfo.InvariantCulture) ?? req.DiameterRaw, F(len), count.ToString(CultureInfo.InvariantCulture) };
        foreach (var d in dims.OrderBy(d => d.Role, StringComparer.OrdinalIgnoreCase))
        {
            header.Add(d.Role);
            cells.Add(d.Value == null ? $"{d.RawText}(결측)" : $"{d.RawText}={F(d.Value.Value)}{d.Unit}");
        }
        if (totalLen != null) { header.Add("합계길이(m)"); cells.Add(F(totalLen.Value)); }
        if (totalKg != null) { header.Add("총중량(kg)"); cells.Add(F(totalKg.Value)); }
        else if (req.TotalRequested) { header.Add("총중량(kg)"); cells.Add("KG_FORBIDDEN(단중 미검증)"); }
        var row = new RebarRow(header, cells);
        steps.Add($"상세 행 셀 {cells.Count}열 계획(PLANNED) — 어댑터 명시 동의 시 새 셀만 생성·기존 표/공유 정의 불변.");

        return new RebarResult(steps, errors, row, totalLen, totalKg, BuildProvenance(req, dims), BuildReceipt(req, totalLen, totalKg));
    }

    private static string BuildProvenance(RebarRequest req, IReadOnlyList<RebarRawDim> dims)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-165 철근제원 PROVENANCE]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"bar_no={req.BarNo} kind={req.Kind}");
        sb.AppendLine($"diameter_raw='{req.DiameterRaw}' diameter_mm={(req.DiameterMm == null ? "NULL" : F(req.DiameterMm.Value))}");
        sb.AppendLine($"entered_length_raw='{req.EnteredLengthRaw}' entered_length_m={F(req.EnteredLengthM!.Value)} unit_declared={req.LengthUnitDeclared}");
        sb.AppendLine($"count={req.Count}");
        foreach (var d in dims)
            sb.AppendLine($"dim_{d.Role}: raw='{d.RawText}' value={(d.Value == null ? "NULL" : F(d.Value.Value))} unit='{d.Unit}'");
        sb.AppendLine($"code_required_length_m={(req.CodeRequiredLengthM == null ? "NULL" : F(req.CodeRequiredLengthM.Value))} (별도 필드)");
        sb.AppendLine($"splice_m={(req.SpliceM == null ? "NULL" : F(req.SpliceM.Value))} anchor_m={(req.AnchorM == null ? "NULL" : F(req.AnchorM.Value))}");
        if (req.Catalog != null)
            sb.AppendLine($"catalog={req.Catalog.CatalogId}/{req.Catalog.RowId} state={req.Catalog.ValidationState} unit_weight={(req.Catalog.UnitWeightKgPerM == null ? "NULL" : F(req.Catalog.UnitWeightKgPerM.Value))} provenance='{req.Catalog.Provenance}'");
        sb.AppendLine("official_formula_basis=UNAVAILABLE (P31702-01/P31703-01 미확보 — 승인 입력+명시 출처 계산만)");
        sb.AppendLine("retained_raw=TRUE");
        return sb.ToString();
    }

    private static RebarResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족.");
        return new RebarResult(steps, errors, null, null, null, "", "result=REFUSED");
    }

    private static string BuildReceipt(RebarRequest req, double? totalLen, double? totalKg)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-165 철근제원 RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"bar_no={req.BarNo}");
        sb.AppendLine($"entered_length_m={F(req.EnteredLengthM!.Value)} count={req.Count}");
        sb.AppendLine($"total_profile={(req.TotalRequested ? "REQUESTED" : "NOT_REQUESTED")}");
        sb.AppendLine($"total_length_m={(totalLen == null ? "NOT_COMPUTED" : F(totalLen.Value))}");
        sb.AppendLine($"total_weight_kg={(totalKg == null ? "NOT_COMPUTED(KG_FORBIDDEN_OR_UNREQUESTED)" : F(totalKg.Value))}");
        sb.AppendLine("source_preservation=TRUE");
        sb.AppendLine("output_commit_status_separate=TRUE (행 계획 PLANNED·쓰기는 어댑터 동의)");
        sb.AppendLine("unit_weight_lookup_neq_theoretical=TRUE");
        sb.AppendLine("code_length_neq_fabrication_length=TRUE");
        sb.AppendLine("splice_anchor_double_add=FORBIDDEN");
        sb.AppendLine("unverified_catalog_kg=FORBIDDEN");
        sb.AppendLine("unit_unknown_dim_excluded_from_calc=TRUE");
        sb.AppendLine("zero_neq_missing=TRUE");
        sb.AppendLine("existing_table_protected=TRUE (새 셀만)");
        sb.AppendLine("table_entity=TABLE_ENTITY_DEFERRED (새 DBText 그리드·검증 API)");
        return sb.ToString();
    }
}