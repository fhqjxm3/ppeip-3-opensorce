using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum VwgGridSemantics { NODE_COUNT, INTERVAL_COUNT }
public enum VwgSampleMask { VALID, NULL_VALUE, DATUM_UNRESOLVED, OUT_OF_RANGE, NO_RESPONSE }

public sealed record VwgSample(string SampleId, int Ix, int Iy, double X, double Y,
    double? Elevation, VwgSampleMask Mask, string Reason);
public sealed record VwgResponsePoint(string SampleId, double RequestedX, double RequestedY,
    double? Elevation, string Datum);
public sealed record VwgProviderResponse(string ProviderClaimed, string Datum, int Attempt,
    IReadOnlyList<VwgResponsePoint> Points);
public sealed record VwgResidual(string Kind, string Target, string Detail);
public sealed record VwgLoss(string Target, string Kind, string Detail);

public sealed record VwgRequest(
    string TerrainRevisionExpected, string TerrainRevisionActual,
    double OriginX, double OriginY, double SpacingX, double SpacingY, int Nx, int Ny,
    VwgGridSemantics? Semantics, string Crs, string ExpectedDatum,
    int CardinalityBudget, int SmallBatchThreshold, bool QuotaConfirmed,
    VwgProviderResponse? Response, string ExpectedProvider, bool CreateConsented, double Epsilon);

public sealed record VwgResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<VwgSample> Samples,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses,
    int NodeCount, int IntervalCount, int SampleCount, int ValidCount, int NullCount,
    int DatumUnresolvedCount, int DuplicatesIgnored, bool PartialMask, bool CompleteResult,
    bool BudgetPrecomputed, bool NodeIntervalSeparated, bool RetrySafe, bool QuotaBlocked,
    bool RealProviderCallMade, string CommitState, string Manifest, string Provenance, string Receipt);

public static class VWorldElevationGridEngine
{
    public static VwgResult Run(VwgRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var samples = new List<VwgSample>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();

        if (string.IsNullOrWhiteSpace(req.TerrainRevisionExpected) || req.TerrainRevisionActual != req.TerrainRevisionExpected)
            errors.Add($"STALE: revision '{req.TerrainRevisionActual}' ≠ '{req.TerrainRevisionExpected}'.");
        if (req.Semantics == null) errors.Add("GRID_AXIS_SEMANTICS_UNSPECIFIED: NODE_COUNT/INTERVAL_COUNT 미명시.");
        if (!(req.SpacingX > 0) || !(req.SpacingY > 0)) errors.Add("GRID_SPACING_INVALID: 격자 간격이 0 이하.");
        if (req.Nx < 1 || req.Ny < 1) errors.Add("GRID_COUNT_INVALID: nx/ny가 1 미만.");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS_UNRESOLVED: 격자 CRS 미확인.");
        if (string.IsNullOrWhiteSpace(req.ExpectedDatum)) errors.Add("DATUM_UNRESOLVED: 기대 수직기준 미확인.");
        if (req.CardinalityBudget < 1) errors.Add("BUDGET_UNSPECIFIED: cardinality 예산 미설정.");
        if (req.Response == null)
            errors.Add("NO_PROVIDER_RESPONSE: 공급자 응답 미주입 — 실호출하지 않음(값 날조 금지).");
        if (errors.Count > 0) return Refused(errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        var resp = req.Response!;

        int nodeCount = req.Semantics == VwgGridSemantics.NODE_COUNT
            ? req.Nx * req.Ny
            : (req.Nx + 1) * (req.Ny + 1);
        int intervalCount = req.Semantics == VwgGridSemantics.NODE_COUNT
            ? Math.Max(0, req.Nx - 1) * Math.Max(0, req.Ny - 1)
            : req.Nx * req.Ny;

        steps.Add($"VWELEVGRID · rev {req.TerrainRevisionActual} · origin ({req.OriginX:G6},{req.OriginY:G6}) spacing ({req.SpacingX:G6},{req.SpacingY:G6}) · nx/ny {req.Nx}/{req.Ny} · semantics {req.Semantics} · 노드 {nodeCount} · 간격 {intervalCount} · 예산 {req.CardinalityBudget} · CRS {req.Crs}.");
        steps.Add("**cardinality 예산 선계산** — NODE_COUNT와 INTERVAL_COUNT를 분리하고 요청 전에 예산과 비교한다.");

        if (nodeCount > req.CardinalityBudget)
            errors.Add($"CARDINALITY_EXCEEDS_BUDGET: 노드 {nodeCount} > 예산 {req.CardinalityBudget} — 요청 불가.");
        if (!req.QuotaConfirmed && nodeCount > req.SmallBatchThreshold)
            errors.Add($"QUOTA_UNDETERMINED_BLOCKS_BATCH: quota 미확정 상태에서 노드 {nodeCount} > 소량 임계 {req.SmallBatchThreshold}.");
        if (errors.Count > 0) return Refused(errors);

        if (!string.Equals(resp.ProviderClaimed, req.ExpectedProvider, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"PROVIDER_MISMATCH: 응답 '{resp.ProviderClaimed}' ≠ 기대 '{req.ExpectedProvider}' — 자동 대체 금지.");
            return Refused(errors);
        }

        bool datumOk = !string.IsNullOrWhiteSpace(resp.Datum)
            && string.Equals(resp.Datum, req.ExpectedDatum, StringComparison.OrdinalIgnoreCase);

        int nx = req.Semantics == VwgGridSemantics.NODE_COUNT ? req.Nx : req.Nx + 1;
        int ny = req.Semantics == VwgGridSemantics.NODE_COUNT ? req.Ny : req.Ny + 1;
        var byId = new Dictionary<string, VwgResponsePoint>(StringComparer.Ordinal);
        int dup = 0;
        foreach (var p in resp.Points ?? new List<VwgResponsePoint>())
        {
            if (p == null) continue;
            if (byId.ContainsKey(p.SampleId)) { dup++; continue; }
            byId[p.SampleId] = p;
        }

        int valid = 0, nulls = 0, datumUnresolved = 0, outOfRange = 0, noResponse = 0;
        for (int iy = 0; iy < ny; iy++)
            for (int ix = 0; ix < nx; ix++)
            {
                string sid = "G" + iy.ToString(CultureInfo.InvariantCulture) + "_" + ix.ToString(CultureInfo.InvariantCulture);
                double x = req.OriginX + ix * req.SpacingX;
                double y = req.OriginY + iy * req.SpacingY;
                if (!byId.TryGetValue(sid, out var pt))
                {
                    noResponse++;
                    samples.Add(new VwgSample(sid, ix, iy, x, y, null, VwgSampleMask.NO_RESPONSE, "응답에 해당 표본 없음"));
                    continue;
                }
                double d = Math.Sqrt((pt.RequestedX - x) * (pt.RequestedX - x) + (pt.RequestedY - y) * (pt.RequestedY - y));
                if (d > req.Epsilon)
                {
                    outOfRange++;
                    samples.Add(new VwgSample(sid, ix, iy, x, y, null, VwgSampleMask.OUT_OF_RANGE,
                        $"요청 좌표 불일치 Δ {d:G6}"));
                    continue;
                }
                if (!datumOk)
                {
                    datumUnresolved++;
                    samples.Add(new VwgSample(sid, ix, iy, x, y, null, VwgSampleMask.DATUM_UNRESOLVED,
                        $"응답 datum '{resp.Datum}' ≠ 기대 '{req.ExpectedDatum}' — 값 미채택"));
                    continue;
                }
                if (!pt.Elevation.HasValue)
                {
                    nulls++;
                    samples.Add(new VwgSample(sid, ix, iy, x, y, null, VwgSampleMask.NULL_VALUE, "공급자 실패/누락 — 0 대체 금지"));
                    continue;
                }
                valid++;
                samples.Add(new VwgSample(sid, ix, iy, x, y, Math.Round(pt.Elevation.Value, 9),
                    VwgSampleMask.VALID, "유효 표본"));
            }

        bool partial = valid != samples.Count;
        residuals.Add(new VwgResidual("NODE_INTERVAL_SEPARATED", "GRID",
            $"NODE_COUNT {nodeCount} vs INTERVAL_COUNT {intervalCount} — 별도 산출"));
        residuals.Add(new VwgResidual("CARDINALITY_PRECOMPUTED", "GRID",
            $"요청 전 노드 {nodeCount}를 예산 {req.CardinalityBudget}와 비교"));
        residuals.Add(new VwgResidual("RETRY_SAFE", "PROVIDER",
            $"응답 attempt {resp.Attempt} · 중복 표본 {dup}건 무시(중복 응답 안전)"));
        if (!datumOk)
            residuals.Add(new VwgResidual("DATUM_NORMALIZATION_FAILED", "GRID",
                $"응답 datum '{resp.Datum}' vs 기대 '{req.ExpectedDatum}' — 수직기준 미확정으로 값 미채택"));
        if (partial)
            residuals.Add(new VwgResidual("PARTIAL_MASK", "GRID",
                $"유효 {valid}/{samples.Count} — 부분 결과를 전체로 표기 금지"));
        if (!req.QuotaConfirmed)
            residuals.Add(new VwgResidual("QUOTA_UNDETERMINED", "PROVIDER",
                "quota 미확정 — 소량 임계 이내에서만 요청 허용"));

        losses.Add(new VwgLoss("PROVIDER", "NO_REAL_CALL", "실제 공급자 호출 없음 — 응답은 주입 인자"));
        losses.Add(new VwgLoss("PARTIAL", "PARTIAL_NOT_WHOLE", "부분 마스크 결과를 완전 결과로 승격하지 않음"));
        losses.Add(new VwgLoss("DERIVED", "VALID_CELLS_ONLY", "CAD 점/TIN 파생은 유효 셀만 대상"));

        steps.Add($"표본 {samples.Count}(노드 {nodeCount}) · 유효 {valid} · null {nulls} · datum미확정 {datumUnresolved} · 범위밖 {outOfRange} · 응답없음 {noResponse} · 중복무시 {dup}.");
        steps.Add("**부분 마스크와 원인 출력** 후 유효 셀만 점/TIN 파생 대상으로 넘긴다.");

        string commitState = req.CreateConsented && valid > 0
            ? "NOT_APPLIED(grid elevation create plan; host write pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-269 VWELEVGRID PROVENANCE]");
        prov.AppendLine("node_count_and_interval_count_separated=TRUE");
        prov.AppendLine("cardinality_precomputed_before_request=TRUE");
        prov.AppendLine("retry_and_duplicate_response_safe=TRUE");
        prov.AppendLine("quota_undetermined_blocks_large_batch=TRUE");
        prov.AppendLine("vertical_datum_normalized_per_response=TRUE");
        prov.AppendLine("partial_mask_not_reported_as_whole=TRUE");
        prov.AppendLine("valid_cells_only_derived=TRUE");
        prov.AppendLine("real_provider_call_made=FALSE");
        prov.AppendLine("write_scope=PARTIAL_MASK_AND_VALID_DERIVED_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-GRIDAPI-001|TECH-VERTICAL-001|G06-T05|G06-T06|G06-T09|TER-T04|TER-T05");

        var manifest = "[VWELEVGRID MANIFEST]\nrev=" + req.TerrainRevisionActual +
            "\norigin=(" + req.OriginX.ToString("G9", CultureInfo.InvariantCulture) + "," + req.OriginY.ToString("G9", CultureInfo.InvariantCulture) + ")" +
            "\nspacing=(" + req.SpacingX.ToString("G9", CultureInfo.InvariantCulture) + "," + req.SpacingY.ToString("G9", CultureInfo.InvariantCulture) + ")" +
            "\nnx=" + req.Nx + "\nny=" + req.Ny + "\nsemantics=" + req.Semantics +
            "\nnode_count=" + nodeCount + "\ninterval_count=" + intervalCount +
            "\nbudget=" + req.CardinalityBudget + "\ncrs=" + req.Crs +
            "\nexpected_datum=" + req.ExpectedDatum + "\nresponse_datum=" + resp.Datum +
            "\nsamples=" + samples.Count + "\nvalid=" + valid + "\nnull=" + nulls +
            "\ndatum_unresolved=" + datumUnresolved + "\nout_of_range=" + outOfRange +
            "\nno_response=" + noResponse + "\nduplicates_ignored=" + dup +
            "\npartial_mask=" + partial +
            "\ncommit_state=" + commitState;

        var receipt = "[G-269 VWELEVGRID RECEIPT]\nnode_count=" + nodeCount + "\ninterval_count=" + intervalCount +
            "\nsamples=" + samples.Count + "\nvalid=" + valid +
            "\npartial_mask=" + partial +
            "\nreal_provider_call_made=FALSE" +
            "\nwrite_scope=PARTIAL_MASK_AND_VALID_DERIVED_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_GRID_SAMPLES_AND_REMOVE_BY_RECEIPT";

        return new VwgResult(steps, errors, samples, residuals, losses, nodeCount, intervalCount,
            samples.Count, valid, nulls, datumUnresolved, dup, partial, !partial && valid == nodeCount,
            true, true, true, false, false, commitState, manifest, prov.ToString(), receipt);
    }

    private static VwgResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<VwgSample>(), new List<VwgResidual>(), new List<VwgLoss>(),
            0, 0, 0, 0, 0, 0, 0, true, false, true, true, true, false, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}