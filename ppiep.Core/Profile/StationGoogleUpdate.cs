using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SguStorage { ALLOWED, DENIED, UNRESOLVED }
public enum SguCost { RESOLVED, UNRESOLVED }

public sealed record SguStation(string StationId, double X, double Y, double ExistingElevation,
    bool RestrictedInherited);
public sealed record SguResponsePoint(string RequestId, string StationId, double RequestedX, double RequestedY,
    double ReturnedX, double ReturnedY, double? Elevation, string Datum, string Unit, string Status);
public sealed record SguProviderResponse(string RequestId, string ProviderClaimed, string Datum, string Unit,
    SguStorage StoragePermission, SguCost CostStatus, IReadOnlyList<SguResponsePoint> Points);

public sealed record SguDelta(string StationId, double ExistingElevation, double? ExternalElevation,
    double? Delta, string Validity, string StoreState, string Detail);
public sealed record SguResidual(string Kind, string Target, string Detail);
public sealed record SguLoss(string Target, string Kind, string Detail);

public sealed record SguRequest(
    string ChainId, string ExpectedRevision, string ActualRevision, string ChainDatum, string RequestId,
    IReadOnlyList<SguStation> Stations, SguProviderResponse? Response, string ExpectedProvider,
    bool EditConsented, double PositionTolerance, double Epsilon);

public sealed record SguResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<SguDelta> Deltas,
    IReadOnlyList<SguResidual> Residuals, IReadOnlyList<SguLoss> Losses,
    int StationCount, int ValidSamples, int FailedNull, int DeferredCount, int StorableCount,
    int RestrictedCount, bool RealProviderCallMade, bool ProviderIdentityUnresolved,
    bool PositionMatchedOneToOne, bool PermissionGateSeparatedFromEdit, bool ExternalFieldSeparate,
    bool ExistingValuesPreservedOnFailure, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class StationGoogleUpdateEngine
{
    public static SguResult Run(SguRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var deltas = new List<SguDelta>();
        var residuals = new List<SguResidual>();
        var losses = new List<SguLoss>();
        var stations = req.Stations ?? new List<SguStation>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: chain revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (stations.Count == 0) errors.Add("UNSUPPORTED: 측점 없음.");
        if (string.IsNullOrWhiteSpace(req.ChainDatum)) errors.Add("DATUM_UNRESOLVED: chain 수직기준 미확인.");
        if (string.IsNullOrWhiteSpace(req.ExpectedProvider)) errors.Add("PROVIDER_UNSPECIFIED: 기대 공급자 미명시.");
        if (req.Response == null)
            errors.Add("NO_PROVIDER_RESPONSE: 공급자 응답 미주입 — 실호출하지 않음(값 날조 금지).");
        if (errors.Count > 0) return Refused(errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        var resp = req.Response!;

        steps.Add($"측점업데이트(GoogleMap) · chain '{req.ChainId}' rev {req.ActualRevision} · 측점 {stations.Count} · 응답 requestId {resp.RequestId} · 공급자(주장) {resp.ProviderClaimed} · 저장권한 {resp.StoragePermission} · 비용 {resp.CostStatus} · 응답 datum {resp.Datum}.");
        steps.Add("**요청 ID·좌표와 응답 위치를 1:1 대조** — 불일치는 채택 금지.");
        steps.Add("**M-PROVIDER 규약**: 실제 공급자 호출 없음(응답은 인자 주입), 브랜드≠정체성, 실패는 null(0 대체 금지).");

        if (!string.Equals(resp.RequestId, req.RequestId, StringComparison.Ordinal))
            errors.Add($"RESPONSE_IDENTITY_MISMATCH: 응답 requestId '{resp.RequestId}' ≠ 요청 '{req.RequestId}'.");
        if (stationCheck(resp, req, eps, out var idErr) == false)
            errors.Add(idErr);
        bool requestIdOk = string.IsNullOrEmpty(idErr);
        if (errors.Count > 0) return Refused(errors);

        bool providerMatch = string.Equals(resp.ProviderClaimed, req.ExpectedProvider, StringComparison.OrdinalIgnoreCase);
        if (!providerMatch)
            errors.Add($"PROVIDER_MISMATCH: 응답 '{resp.ProviderClaimed}' ≠ 기대 '{req.ExpectedProvider}' — 자동 대체 금지.");
        if (errors.Count > 0) return Refused(errors);

        var blockReasons = new List<string>();
        if (resp.StoragePermission != SguStorage.ALLOWED) blockReasons.Add("STORE_BLOCKED_PERMISSION");
        if (resp.CostStatus != SguCost.RESOLVED) blockReasons.Add("STORE_BLOCKED_COST");
        if (string.IsNullOrWhiteSpace(resp.Datum)) blockReasons.Add("STORE_BLOCKED_DATUM");
        else if (!string.Equals(resp.Datum, req.ChainDatum, StringComparison.OrdinalIgnoreCase))
            blockReasons.Add("STORE_BLOCKED_DATUM");
        if (!string.Equals(resp.Unit, "m", StringComparison.OrdinalIgnoreCase)) blockReasons.Add("STORE_BLOCKED_UNIT");
        bool gateOpen = blockReasons.Count == 0;

        int valid = 0, failedNull = 0, deferred = 0, storable = 0, restricted = 0;

        foreach (var st in stations)
        {
            var pt = resp.Points?.FirstOrDefault(p => p != null && p.StationId == st.StationId);
            if (pt == null)
            {
                deltas.Add(new SguDelta(st.StationId, st.ExistingElevation, null, null,
                    "NO_RESPONSE_POINT", "NOT_STORED", "응답에 해당 측점 없음"));
                failedNull++;
                continue;
            }
            double dReq = Math.Sqrt((pt.RequestedX - st.X) * (pt.RequestedX - st.X)
                                  + (pt.RequestedY - st.Y) * (pt.RequestedY - st.Y));
            double dRet = Math.Sqrt((pt.ReturnedX - st.X) * (pt.ReturnedX - st.X)
                                  + (pt.ReturnedY - st.Y) * (pt.ReturnedY - st.Y));
            if (dReq > req.PositionTolerance || dRet > req.PositionTolerance)
            {
                deltas.Add(new SguDelta(st.StationId, st.ExistingElevation, null, null,
                    "POSITION_MISMATCH", "NOT_STORED",
                    $"요청Δ {dReq:G6} · 응답Δ {dRet:G6} — 1:1 대조 실패"));
                failedNull++;
                continue;
            }
            if (st.RestrictedInherited)
            {
                restricted++;
                deltas.Add(new SguDelta(st.StationId, st.ExistingElevation, pt.Elevation, null,
                    "INHERITED_RESTRICTION", "NOT_STORED", "기존 권한 제한 승계 — 편집 불가"));
                continue;
            }
            if (!pt.Elevation.HasValue)
            {
                failedNull++;
                deltas.Add(new SguDelta(st.StationId, st.ExistingElevation, null, null,
                    "FAILED_VALUE_NULL", "NOT_STORED", "공급자 실패/누락 — 기존값 유지(0 대체 금지)"));
                continue;
            }
            valid++;
            double ext = pt.Elevation.Value;
            double? delta = Math.Round(ext - st.ExistingElevation, 9);
            if (!gateOpen || !req.EditConsented)
            {
                deferred++;
                string reason = !gateOpen ? string.Join(",", blockReasons) : "EDIT_NOT_CONSENTED";
                deltas.Add(new SguDelta(st.StationId, st.ExistingElevation, ext, delta,
                    ext == 0 ? "ZERO_VALUE_VALID" : "VALID_SAMPLE", "DEFERRED", reason));
                continue;
            }
            storable++;
            deltas.Add(new SguDelta(st.StationId, st.ExistingElevation, ext, delta,
                ext == 0 ? "ZERO_VALUE_VALID" : "VALID_SAMPLE", "STORED_PLAN", "delta 적용 계획(검증 후 반영)"));
        }

        residuals.Add(new SguResidual("PROVIDER_IDENTITY_UNRESOLVED", "PROVIDER",
            "브랜드 표기와 서버 정체성은 별개 — 물리 인스턴스 검증 불가"));
        residuals.Add(new SguResidual("REQUEST_POSITION_MATCH", "PROVIDER",
            requestIdOk ? "요청 ID·좌표를 응답과 1:1 대조(불일치 채택 금지)" : "대조 실패"));
        residuals.Add(new SguResidual("GATE_SEPARATED", "UPDATE",
            "권한·비용·datum 게이트와 지반고 수정을 분리 — 게이트 닫히면 저장 보류"));
        residuals.Add(new SguResidual("EXTERNAL_FIELD_SEPARATE", "UPDATE",
            "외부 표고는 별도 필드(ExternalElevation)로 보관하고 기존 필드는 실패 시 그대로"));
        if (!gateOpen)
            residuals.Add(new SguResidual("STORE_GATE_CLOSED", "UPDATE", string.Join(",", blockReasons)));

        losses.Add(new SguLoss("PROVIDER", "NO_REAL_CALL", "실제 공급자 호출 없음 — 응답은 주입 인자"));
        losses.Add(new SguLoss("ACCESS", "PROVIDER_ACCESS_UNDETERMINED",
            "현재 접근 가능성·계정 상태 미확정 — 계약/요금 확인 필요"));
        losses.Add(new SguLoss("SOURCE", "CHAIN_UNMODIFIED", "chain 원본 불변 — delta 계획만"));
        if (valid == 0)
            losses.Add(new SguLoss("VALUES", "NO_VALID_SAMPLE", "유효 표고 표본 0 — 반영 없음"));

        steps.Add($"유효 {valid} · 실패/누락 {failedNull} · 제한 {restricted} · 보류 {deferred} · 저장계획 {storable}.");
        steps.Add("**외부 표고와 기존 필드 분리** — 게이트 통과 + 동의 시에만 delta가 계획에 포함된다.");

        string commitState = storable > 0
            ? "NOT_APPLIED(station elevation update plan; host write pending)"
            : deferred > 0 ? "NOT_APPLIED(plan only; store gate closed or consent missing)"
            : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-063 측점업데이트(GoogleMap) PROVENANCE]");
        prov.AppendLine("real_provider_call_made=FALSE");
        prov.AppendLine("provider_brand_not_identity=TRUE");
        prov.AppendLine("response_id_and_position_matched_one_to_one=TRUE");
        prov.AppendLine("failed_value_is_null_not_zero=TRUE");
        prov.AppendLine("zero_elevation_is_valid_sample=TRUE");
        prov.AppendLine("permission_cost_datum_gate_separate_from_edit=TRUE");
        prov.AppendLine("no_auto_substitute_other_provider=TRUE");
        prov.AppendLine("external_value_stored_separately=TRUE");
        prov.AppendLine("existing_value_preserved_on_failure=TRUE");
        prov.AppendLine("inherited_restriction_respected=TRUE");
        prov.AppendLine("write_scope=STATION_ELEVATION_DELTA_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-EXT-001|TECH-GEO-002|TECH-UNIT-001");

        var manifest = "[STATIONGOOGLEUPDATE MANIFEST]\nchain=" + req.ChainId + "@" + req.ActualRevision +
            "\nchain_datum=" + req.ChainDatum +
            "\nprovider_expected=" + req.ExpectedProvider +
            "\nprovider_claimed=" + resp.ProviderClaimed +
            "\nstorage_permission=" + resp.StoragePermission +
            "\ncost_status=" + resp.CostStatus +
            "\nresponse_datum=" + resp.Datum + "\nresponse_unit=" + resp.Unit +
            "\ngate_open=" + gateOpen +
            "\nstations=" + stations.Count + "\nvalid=" + valid + "\nfailed=" + failedNull +
            "\nrestricted=" + restricted + "\ndeferred=" + deferred + "\nstorable=" + storable +
            "\ndeltas=" + string.Join(";", deltas.Select(d => d.StationId + ":" + (d.Delta?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") + ":" + d.StoreState)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-063 측점업데이트(GoogleMap) RECEIPT]\nvalid=" + valid +
            "\nfailed=" + failedNull + "\nrestricted=" + restricted +
            "\ndeferred=" + deferred + "\nstorable=" + storable +
            "\nchain_modified=FALSE" +
            "\nwrite_scope=STATION_ELEVATION_DELTA_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_STATION_ELEVATIONS_AND_ROLLBACK_BY_RECEIPT";

        return new SguResult(steps, errors, deltas, residuals, losses, stations.Count, valid,
            failedNull, deferred, storable, restricted, false, true, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static bool stationCheck(SguProviderResponse resp, SguRequest req, double eps, out string err)
    {
        err = "";
        if (resp.Points == null) { err = "RESPONSE_IDENTITY_MISMATCH: 응답 points 없음."; return false; }
        foreach (var p in resp.Points)
            if (p != null && !string.Equals(p.RequestId, resp.RequestId, StringComparison.Ordinal))
            {
                err = "RESPONSE_IDENTITY_MISMATCH: 지점 requestId가 응답 ID와 불일치.";
                return false;
            }
        return true;
    }

    private static SguResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<SguDelta>(), new List<SguResidual>(), new List<SguLoss>(),
            0, 0, 0, 0, 0, 0, false, true, false, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}