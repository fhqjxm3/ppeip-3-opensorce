using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum GcrAddressType { ROAD, LOT, UNSPECIFIED }
public enum GcrStorageRight { ALLOWED, DENIED, UNRESOLVED }
public enum GcrCadastralState { NOT_REQUESTED, BLOCKED, VERIFIED, INVALID }

public sealed record GcrCandidate(string CandidateId, string AddressId, string AddressText,
    GcrAddressType Type, string DataAsOf, GcrStorageRight StorageRight,
    double ReturnedX, double ReturnedY, string ProviderId);
public sealed record GcrGeocodeResponse(string ProviderClaimed, string Crs,
    IReadOnlyList<GcrCandidate> Candidates);
public sealed record GcrBoundaryVertex(double X, double Y);
public sealed record GcrCadastralResponse(string ProviderClaimed, string Datum,
    GcrStorageRight StorageRight, string GeometryApi, IReadOnlyList<GcrBoundaryVertex> Boundary,
    bool Closed, string LotLabel);

public sealed record GcrSelected(string CandidateId, string AddressId, string AddressText,
    GcrAddressType Type, string DataAsOf, double ReturnedX, double ReturnedY, double PointOffset);
public sealed record GcrResidual(string Kind, string Target, string Detail);
public sealed record GcrLoss(string Target, string Kind, string Detail);

public sealed record GcrRequest(
    string ExpectedRevision, string ActualRevision,
    double SelectedX, double SelectedY, string Crs, GcrAddressType? AddressType,
    GcrGeocodeResponse? Geocode, GcrCadastralResponse? Cadastral, string? SelectedCandidateId,
    string ExpectedProvider, bool DrawConsented, double PositionTolerance, double Epsilon);

public sealed record GcrResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<GcrCandidate> Candidates, GcrSelected? Selection,
    IReadOnlyList<GcrBoundaryVertex> BoundaryMark, string LotText, GcrCadastralState CadastralState,
    IReadOnlyList<GcrResidual> Residuals, IReadOnlyList<GcrLoss> Losses,
    int CandidateCount, bool SelectionRequired, bool PointVsReturnedSeparate,
    bool AddressIsNotCadastralEvidence, bool CadastralLookupSeparate, bool RealProviderCallMade,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class GeocodeAddressEngine
{
    public static GcrResult Run(GcrRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<GcrResidual>();
        var losses = new List<GcrLoss>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS_UNRESOLVED: 선택점 CRS 미확인.");
        if (req.AddressType == null || req.AddressType == GcrAddressType.UNSPECIFIED)
            errors.Add("ADDRESS_TYPE_UNSPECIFIED: 주소 종류(ROAD/LOT) 미명시.");
        if (req.Geocode == null)
            errors.Add("NO_PROVIDER_RESPONSE: 역지오코딩 응답 미주입 — 실호출하지 않음(값 날조 금지).");
        if (string.IsNullOrWhiteSpace(req.ExpectedProvider))
            errors.Add("PROVIDER_UNSPECIFIED: 기대 공급자 미명시.");

        if (errors.Count > 0) return Refused(errors);

        var geo = req.Geocode!;
        steps.Add($"좌표로주소입력 · 선택점 ({req.SelectedX:G6},{req.SelectedY:G6}) · CRS {req.Crs} · address type {req.AddressType} · 공급자(주장) {geo.ProviderClaimed} · 후보 {geo.Candidates?.Count ?? 0}.");
        steps.Add("**역지오코딩 후보를 주소 종류/ID/데이터 시점·저장 권리로 구분** — 선택 전 임의 확정 금지.");
        steps.Add("**선택점과 반환 위치를 구별**하고, 지적경계는 별도 권한·geometry API로 분리 조회.");

        if (!string.Equals(geo.ProviderClaimed, req.ExpectedProvider, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"PROVIDER_MISMATCH: 응답 '{geo.ProviderClaimed}' ≠ 기대 '{req.ExpectedProvider}' — 자동 대체 금지.");
            return Refused(errors);
        }
        if (!string.Equals(geo.Crs, req.Crs, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"CRS_UNRESOLVED: 응답 CRS '{geo.Crs}' ≠ 선택점 CRS '{req.Crs}' — 좌표계 불일치.");
            return Refused(errors);
        }

        var candidates = new List<GcrCandidate>();
        foreach (var c in geo.Candidates ?? new List<GcrCandidate>())
        {
            if (c == null) continue;
            if (string.IsNullOrWhiteSpace(c.AddressId) || string.IsNullOrWhiteSpace(c.DataAsOf))
            {
                residuals.Add(new GcrResidual("METADATA_MISSING", c.CandidateId,
                    "주소 ID 또는 기준일 누락 — 후보로 채택하지 않음"));
                continue;
            }
            candidates.Add(c);
        }

        GcrSelected? sel = null;
        if (candidates.Count == 0)
        {
            errors.Add("CANDIDATE_NOT_FOUND: 채택 가능한 주소 후보 없음.");
            return Refused(errors);
        }
        if (string.IsNullOrWhiteSpace(req.SelectedCandidateId))
        {
            residuals.Add(new GcrResidual("SELECTION_REQUIRED", "ADDRESS",
                $"후보 {candidates.Count}건 — 사용자가 선택하기 전에는 임의 확정하지 않음"));
            losses.Add(new GcrLoss("SELECTION", "NO_AUTO_PICK", "후보 자동 선택 금지(최근접/첫 항목 휴리스틱 없음)"));
            string planOnly = "NOT_APPLIED(plan only; selection required)";
            var manifest0 = BuildManifest(req, candidates, null, GcrCadastralState.NOT_REQUESTED, planOnly);
            var prov0 = BuildProv(0);
            var receipt0 = BuildReceipt(0, false, GcrCadastralState.NOT_REQUESTED, planOnly);
            return new GcrResult(steps, errors, candidates, null, new List<GcrBoundaryVertex>(), "",
                GcrCadastralState.NOT_REQUESTED, residuals, losses, candidates.Count, true, true, true,
                true, false, planOnly, manifest0, prov0, receipt0);
        }

        var chosen = candidates.FirstOrDefault(c => c.CandidateId == req.SelectedCandidateId);
        if (chosen == null)
        {
            errors.Add($"CANDIDATE_NOT_FOUND: 선택 후보 '{req.SelectedCandidateId}' 가 응답에 없음.");
            return Refused(errors);
        }

        double off = Math.Sqrt((chosen.ReturnedX - req.SelectedX) * (chosen.ReturnedX - req.SelectedX)
                             + (chosen.ReturnedY - req.SelectedY) * (chosen.ReturnedY - req.SelectedY));
        sel = new GcrSelected(chosen.CandidateId, chosen.AddressId, chosen.AddressText, chosen.Type,
            chosen.DataAsOf, Math.Round(chosen.ReturnedX, 9), Math.Round(chosen.ReturnedY, 9), Math.Round(off, 9));
        residuals.Add(new GcrResidual("POINT_VS_RETURNED", "ADDRESS",
            $"선택점과 반환 위치 분리 기록 — 오프셋 {off:G6} (선택점을 반환 위치로 치환하지 않음)"));
        if (off > req.PositionTolerance)
            residuals.Add(new GcrResidual("POSITION_OFFSET_LARGE", "ADDRESS",
                $"오프셋 {off:G6} > 공차 {req.PositionTolerance:G6} — 표시 전 확인 필요"));
        if (chosen.StorageRight != GcrStorageRight.ALLOWED)
            residuals.Add(new GcrResidual("STORAGE_RIGHT_LIMITED", "ADDRESS",
                $"저장 권리 {chosen.StorageRight} — 영구 저장 보류, 표시만"));

        var boundary = new List<GcrBoundaryVertex>();
        string lotText = "";
        var cstate = GcrCadastralState.NOT_REQUESTED;
        if (req.Cadastral != null)
        {
            var cad = req.Cadastral;
            if (cad.StorageRight != GcrStorageRight.ALLOWED || string.IsNullOrWhiteSpace(cad.GeometryApi))
            {
                cstate = GcrCadastralState.BLOCKED;
                residuals.Add(new GcrResidual("CADASTRAL_LOOKUP_BLOCKED", "CADASTRAL",
                    $"권한 {cad.StorageRight} · geometry API '{cad.GeometryApi}' — 경계/지번 문자 생성 금지"));
                losses.Add(new GcrLoss("CADASTRAL", "BOUNDARY_NOT_DRAWN",
                    "주소 응답은 지적경계 증거가 아님 — 검증된 경계 없이는 생성하지 않음"));
            }
            else if (cad.Boundary == null || cad.Boundary.Count < 3 || !cad.Closed)
            {
                cstate = GcrCadastralState.INVALID;
                residuals.Add(new GcrResidual("BOUNDARY_INVALID", "CADASTRAL",
                    $"경계 vertex {cad.Boundary?.Count ?? 0} · closed {cad.Closed} — 닫힌 폴리곤 아님"));
                losses.Add(new GcrLoss("CADASTRAL", "BOUNDARY_NOT_DRAWN", "검증 실패 경계는 생성 금지"));
            }
            else
            {
                cstate = GcrCadastralState.VERIFIED;
                boundary.AddRange(cad.Boundary);
                lotText = cad.LotLabel ?? "";
                residuals.Add(new GcrResidual("BOUNDARY_VERIFIED", "CADASTRAL",
                    $"검증된 경계 vertex {boundary.Count} · 지번 문자 '{(string.IsNullOrEmpty(lotText) ? "NONE" : lotText)}'"));
            }
        }
        else
        {
            residuals.Add(new GcrResidual("CADASTRAL_SEPARATE_NOT_REQUESTED", "CADASTRAL",
                "지적경계는 별도 조회 대상 — 주소 응답만으로 경계를 만들지 않음"));
        }

        losses.Add(new GcrLoss("PROVIDER", "NO_REAL_CALL", "실제 공급자 호출 없음 — 응답은 주입 인자"));
        losses.Add(new GcrLoss("EVIDENCE", "ADDRESS_IS_NOT_CADASTRAL_EVIDENCE",
            "주소 응답은 지적 경계 증거 아님(별도 권한·geometry API 필요)"));
        losses.Add(new GcrLoss("SOURCE", "SELECTED_POINT_UNMODIFIED", "선택점·원본 불변 — 표시만"));

        steps.Add($"후보 {candidates.Count} · 선택 {chosen.CandidateId}({chosen.Type}, 기준일 {chosen.DataAsOf}) · 반환위치 오프셋 {off:G6} · 지적경계 {cstate}.");
        steps.Add("**검증된 경계가 있을 때만 경계/지번 문자 생성** — 표시 그룹만 파생.");

        string commitState = req.DrawConsented
            ? "NOT_APPLIED(geocode address draw plan; host draw pending)" : "NOT_APPLIED(plan only)";

        var manifest = BuildManifest(req, candidates, sel, cstate, commitState);
        var prov = BuildProv(candidates.Count);
        var receipt = BuildReceipt(candidates.Count, true, cstate, commitState);

        return new GcrResult(steps, errors, candidates, sel, boundary, lotText, cstate, residuals, losses,
            candidates.Count, false, true, true, true, false, commitState, manifest, prov, receipt);
    }

    private static string BuildManifest(GcrRequest req, List<GcrCandidate> candidates, GcrSelected? sel,
        GcrCadastralState cstate, string commitState) =>
        "[GEOCODEADDRESS MANIFEST]\nselected_point=(" +
        req.SelectedX.ToString("G9", CultureInfo.InvariantCulture) + "," +
        req.SelectedY.ToString("G9", CultureInfo.InvariantCulture) + ")" +
        "\ncrs=" + req.Crs + "\naddress_type=" + req.AddressType +
        "\nprovider_expected=" + req.ExpectedProvider +
        "\nprovider_claimed=" + (req.Geocode?.ProviderClaimed ?? "NONE") +
        "\ncandidates=" + candidates.Count +
        "\ncandidate_ids=" + string.Join(";", candidates.Select(c => c.CandidateId + ":" + c.Type + ":" + c.DataAsOf)) +
        "\nselected=" + (sel == null ? "NONE" : sel.CandidateId) +
        "\naddress_id=" + (sel?.AddressId ?? "NONE") +
        "\ndata_as_of=" + (sel?.DataAsOf ?? "NONE") +
        "\nreturned_point=" + (sel == null ? "NONE" :
            "(" + sel.ReturnedX.ToString("G9", CultureInfo.InvariantCulture) + "," +
            sel.ReturnedY.ToString("G9", CultureInfo.InvariantCulture) + ")") +
        "\npoint_offset=" + (sel?.PointOffset.ToString("G9", CultureInfo.InvariantCulture) ?? "NONE") +
        "\ncadastral_state=" + cstate +
        "\ncommit_state=" + commitState;

    private static string BuildProv(int candidates) =>
        "[G-274 좌표로주소입력 PROVENANCE]\n" +
        "geocode_and_cadastral_lookup_separate=TRUE\n" +
        "candidate_metadata_id_type_asof_preserved=TRUE\n" +
        "no_auto_selection_before_user_choice=TRUE\n" +
        "selected_point_and_returned_point_separate=TRUE\n" +
        "boundary_requires_verified_geometry_api=TRUE\n" +
        "address_is_not_cadastral_evidence=TRUE\n" +
        "real_provider_call_made=FALSE\n" +
        "provider_brand_not_identity=TRUE\n" +
        "write_scope=ADDRESS_CANDIDATE_AND_VERIFIED_BOUNDARY_DISPLAY_ONLY\n" +
        "evidence=INHERITED_ONLY_NO_FACT_UPGRADE\n" +
        "reuse=TECH-AXIS-001|G06-T05|G06-T06|G06-T10\n" +
        "candidates_considered=" + candidates;

    private static string BuildReceipt(int candidates, bool selected, GcrCadastralState cstate, string commitState) =>
        "[G-274 좌표로주소입력 RECEIPT]\ncandidates=" + candidates +
        "\nselected=" + selected +
        "\ncadastral_state=" + cstate +
        "\nselected_point_modified=FALSE\nsource_modified=FALSE" +
        "\nwrite_scope=ADDRESS_CANDIDATE_AND_VERIFIED_BOUNDARY_DISPLAY_ONLY" +
        "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
        "\nrecovery=READBACK_ADDRESS_DISPLAY_GROUP_AND_REMOVE_BY_RECEIPT";

    private static GcrResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<GcrCandidate>(), null, new List<GcrBoundaryVertex>(), "",
            GcrCadastralState.NOT_REQUESTED, new List<GcrResidual>(), new List<GcrLoss>(),
            0, false, true, true, true, false, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}