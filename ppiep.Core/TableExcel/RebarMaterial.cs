using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum RebarWastePolicy { None, Percent, FixedM }

public sealed record RebarSourceRow(
    string RowId, string BarNo, string Grade, string CatalogRevision,
    double? ApprovedCutLengthM, int? Count,
    double? UnitWeightKgPerM, string WeightState, string WeightProvenance,
    string ShapeRef, RebarWastePolicy Waste, double? WasteValue,
    double? SpliceM, double? AnchorM);

public sealed record RebarBbsRow(
    string BarNo, string Grade, int Count,
    decimal UnitLengthM, decimal RawTotalM, decimal WasteM, decimal TotalWithWasteM,
    decimal? WeightKg, string WeightNote);

public sealed record RebarExcluded(string RowId, string BarNo, string Reason);

public sealed record RebarMaterialRequest(
    string Revision,
    IReadOnlyList<RebarSourceRow> Rows,
    bool PlacementRequested,
    string TableKind,
    double InsertX,
    double InsertY);

public sealed record RebarMaterialResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<RebarBbsRow> Bbs,
    IReadOnlyList<RebarExcluded> Excluded,
    decimal RawTotalLengthM,
    decimal? TotalWeightKg,
    int MassExcludedCount,
    string Provenance,
    string Receipt,
    IReadOnlyList<string> PlacementHeader,
    IReadOnlyList<IReadOnlyList<string>> PlacementRows);

public static class RebarMaterialEngine
{
    private static string F(double d) => d.ToString("R", CultureInfo.InvariantCulture);
    private static string D(decimal d) => d.ToString(CultureInfo.InvariantCulture);
    private static bool Finite(double d) => !double.IsNaN(d) && !double.IsInfinity(d);

    public static RebarMaterialResult Run(RebarMaterialRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: 재료표 revision 명시 필수.");
        var rows = req.Rows ?? Array.Empty<RebarSourceRow>();
        if (rows.Count == 0) errors.Add("ROWS_REQUIRED: 소스 철근제원 행 1건 이상(선택 승인 결과).");
        if (rows.Select(r => r.RowId).Distinct().Count() != rows.Count) errors.Add("DUPLICATE_ROWID: 소스 행 ID 중복 거절.");
        if (req.PlacementRequested && req.TableKind != "HIBAR" && req.TableKind != "REBAR")
            errors.Add("TABLE_KIND_REQUIRED: 배치 종류 HIBAR/REBAR 명시 필수(기본값 없음).");
        if (errors.Count > 0) return Empty(steps, errors);

        var bbs = new List<RebarBbsRow>();
        var excluded = new List<RebarExcluded>();
        decimal rawTotal = 0m, weightTotal = 0m;
        bool anyWeight = false, massPartial = false;
        int massExcluded = 0;
        foreach (var r in rows)
        {
            string? why = null;
            if (string.IsNullOrWhiteSpace(r.BarNo) || string.IsNullOrWhiteSpace(r.Grade) || string.IsNullOrWhiteSpace(r.CatalogRevision))
                why = "IDENTITY_REQUIRED: 번호/등급/카탈로그 revision 필수.";
            else if (r.Count == null || r.Count <= 0) why = "INVALID_COUNT: 개수 양의 정수 필수.";
            else if (r.ApprovedCutLengthM == null || !Finite(r.ApprovedCutLengthM.Value) || r.ApprovedCutLengthM <= 0)
                why = "LENGTH_INVALID: 승인 가공 길이 양수 필수(결측/0 거절).";
            else if (r.SpliceM is > 0 && r.AnchorM is > 0)
                why = "SPLICE_ANCHOR_DOUBLE_ADD: 이음+정착 동시 가산 금지.";
            else if (r.Waste != RebarWastePolicy.None && (r.WasteValue == null || !Finite(r.WasteValue.Value) || r.WasteValue < 0
                || (r.Waste == RebarWastePolicy.Percent && r.WasteValue > 100)))
                why = "WASTE_INVALID: waste 값 명시(Percent 0~100/FixedM 0 이상).";
            if (why != null) { excluded.Add(new RebarExcluded(r.RowId, r.BarNo, why)); continue; }

            decimal unit = (decimal)r.ApprovedCutLengthM!.Value;
            decimal raw = unit * r.Count!.Value;
            decimal waste = r.Waste switch
            {
                RebarWastePolicy.Percent => raw * (decimal)r.WasteValue!.Value / 100m,
                RebarWastePolicy.FixedM => (decimal)r.WasteValue!.Value * r.Count!.Value,
                _ => 0m,
            };
            decimal withWaste = raw + waste;
            decimal? kg = null;
            string note;
            if (r.WeightState == "VERIFIED" && r.UnitWeightKgPerM > 0 && !string.IsNullOrWhiteSpace(r.WeightProvenance))
            {
                kg = withWaste * (decimal)r.UnitWeightKgPerM.Value;
                weightTotal += kg.Value;
                anyWeight = true;
                note = $"VERIFIED({F(r.UnitWeightKgPerM.Value)} kg/m·'{r.WeightProvenance}')";
            }
            else
            {
                note = "KG_FORBIDDEN(단중 미검증/출처 부재)";
                massExcluded++;
                massPartial = true;
            }
            rawTotal += raw;
            bbs.Add(new RebarBbsRow(r.BarNo, r.Grade, r.Count!.Value, unit, raw, waste, withWaste, kg, note));
        }
        steps.Add($"BBS {bbs.Count}행 집계 · 제외 {excluded.Count}행(사유 별도) · 원시 합계 {D(rawTotal)} m(decimal 정밀·waste 미포함).");
        if (massPartial) steps.Add($"중량 부분 집계: 미검증 {massExcluded}행 혼입 금지(partial_mass=TRUE) · 검증 합계 {D(weightTotal)} kg(waste 포함 구입량 기준).");
        else if (anyWeight) steps.Add($"중량 전체 집계 {D(weightTotal)} kg(전 행 VERIFIED).");
        else steps.Add("중량 산출 없음(전 행 단중 미확보 — kg 금지).");

        var prov = new StringBuilder();
        prov.AppendLine("[G-166 철근재료표 PROVENANCE]");
        prov.AppendLine($"revision={req.Revision}");
        foreach (var r in rows)
            prov.AppendLine($"source {r.RowId}: bar={r.BarNo} grade={r.Grade} cat_rev={r.CatalogRevision} len={(r.ApprovedCutLengthM == null ? "NULL" : F(r.ApprovedCutLengthM.Value))} count={(r.Count == null ? "NULL" : r.Count.Value.ToString(CultureInfo.InvariantCulture))} uw={(r.UnitWeightKgPerM == null ? "NULL" : F(r.UnitWeightKgPerM.Value))} state='{r.WeightState}' prov='{r.WeightProvenance}' shape='{r.ShapeRef}' waste={r.Waste}/{(r.WasteValue == null ? "NULL" : F(r.WasteValue.Value))}");
        foreach (var ex in excluded) prov.AppendLine($"excluded {ex.RowId}({ex.BarNo}): {ex.Reason}");
        prov.AppendLine("official_formula_basis=UNAVAILABLE (승인 입력+명시 출처 계산만)");
        prov.AppendLine("waste_interpretation=Percent:raw×pct/100, FixedM:bar당고정×count (명시 기록)");
        prov.AppendLine("weight_basis=TOTAL_WITH_WASTE (구입량 기준·명시 기록)");
        prov.AppendLine("raw_total_exact_decimal=TRUE");

        var header = new List<string>();
        var placement = new List<IReadOnlyList<string>>();
        if (req.PlacementRequested)
        {
            header.AddRange(new[] { "번호", "등급", "개수", "단위길이(m)", "원시합계(m)", "waste(m)", "총길이(m)", "중량(kg)" });
            foreach (var b in bbs)
                placement.Add(new[] { b.BarNo, b.Grade, b.Count.ToString(CultureInfo.InvariantCulture), D(b.UnitLengthM), D(b.RawTotalM), D(b.WasteM), D(b.TotalWithWasteM), b.WeightKg == null ? b.WeightNote : D(b.WeightKg.Value) });
            placement.Add(new[] { "합계", "", "", "", D(rawTotal), "", "", anyWeight ? D(weightTotal) + (massPartial ? "(부분)" : "") : "KG_FORBIDDEN" });
            steps.Add($"배치 계획 {req.TableKind} @({F(req.InsertX)},{F(req.InsertY)}) — 새 텍스트 그리드 {placement.Count}행(어댑터 동의 시 새 셀만·기존 표 불변).");
        }
        else steps.Add("배치 미요청 — 계산만(무쓰기).");

        return new RebarMaterialResult(steps, errors, bbs, excluded, rawTotal,
            anyWeight ? weightTotal : (decimal?)null, massExcluded, prov.ToString(),
            BuildReceipt(req, bbs.Count, excluded.Count, rawTotal, anyWeight, massPartial),
            header, placement);
    }

    private static RebarMaterialResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족.");
        return new RebarMaterialResult(steps, errors, Array.Empty<RebarBbsRow>(), Array.Empty<RebarExcluded>(),
            0m, null, 0, "", "result=REFUSED", Array.Empty<string>(), Array.Empty<IReadOnlyList<string>>());
    }

    private static string BuildReceipt(RebarMaterialRequest req, int bbsCount, int excludedCount, decimal rawTotal, bool anyWeight, bool massPartial)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-166 철근재료표 RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"bbs_rows={bbsCount} excluded_rows={excludedCount}");
        sb.AppendLine($"raw_total_length_m={D(rawTotal)} (decimal 정밀·waste 미포함)");
        sb.AppendLine($"mass_status={(anyWeight ? (massPartial ? "PARTIAL" : "FULL") : "NONE(KG_FORBIDDEN)")}");
        sb.AppendLine($"placement={(req.PlacementRequested ? req.TableKind : "NOT_REQUESTED")}");
        sb.AppendLine("unverified_catalog_mass=FORBIDDEN");
        sb.AppendLine("splice_anchor_double_add=FORBIDDEN");
        sb.AppendLine("unit_weight_lookup_neq_theoretical=TRUE");
        sb.AppendLine("excluded_rows_reasoned=TRUE");
        sb.AppendLine("source_preservation=TRUE");
        sb.AppendLine("new_table_only=TRUE (기존 표/공유 정의 불변)");
        sb.AppendLine("table_entity=TABLE_ENTITY_DEFERRED (새 DBText 그리드·검증 API)");
        return sb.ToString();
    }
}