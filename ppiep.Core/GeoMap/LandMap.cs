using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public enum LdmIntent { Unset, Query, Issue, Authenticity }
public enum LdmMode { Unset, Request, Display, ExplicitSave }

public sealed record LdmParcel(string CandidateId, string Address, string ParcelId);

public sealed record LdmRequest(
    IReadOnlyList<LdmParcel> Parcels, LdmIntent Intent, LdmMode Mode,
    bool OfficialSupportConfirmed, bool RightsConfirmed,
    string ExpectedRevision, string ActualRevision);

public sealed record LdmMapCandidate(string CandidateId, string ParcelId, string MapRef, bool IsOfficialCertificate);

public sealed record LdmResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<LdmMapCandidate> MapCandidates,
    string QueryStatus, string SaveStatus, string IssueStatus, string AuthenticityStatus,
    bool NoAuthStored, bool SensitiveMinimized,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class LandMapEngine
{
    public static LdmResult Run(LdmRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Intent == LdmIntent.Unset) errors.Add("INTENT_REQUIRED: 조회/발급/진위 의도 명시.");
        if (req.Mode == LdmMode.Unset) errors.Add("MODE_REQUIRED: REQUEST/DISPLAY/EXPLICIT_SAVE 명시.");
        if (req.Parcels.Count == 0) errors.Add("EMPTY_PARCELS: 주소/필지 후보 부재 — 무변경.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var candidates = new List<LdmMapCandidate>();
        foreach (var p in req.Parcels)
            candidates.Add(new LdmMapCandidate(p.CandidateId, p.ParcelId, "MAP_" + p.ParcelId, false));

        string queryStatus = "QUERY_CANDIDATES_READY_NOT_CERTIFICATE";
        string saveStatus = "NOT_REQUESTED";
        string issueStatus = "NOT_REQUESTED";
        string authStatus = "NOT_REQUESTED";

        if (req.Mode == LdmMode.ExplicitSave)
        {
            saveStatus = req.RightsConfirmed ? "SAVE_AUTHORIZED_PENDING_ACTUAL" : "SAVE_DENIED_NO_RIGHTS";
            if (!req.RightsConfirmed) errors.Add("SAVE_DENIED_NO_RIGHTS: 권리 미확인 — 저장 금지.");
        }
        if (req.Intent == LdmIntent.Issue)
        {
            if (!req.OfficialSupportConfirmed) issueStatus = "ISSUE_NOT_PERFORMED_OFFICIAL_UNCONFIRMED";
            else if (!req.RightsConfirmed) issueStatus = "ISSUE_NOT_PERFORMED_RIGHTS_UNCONFIRMED";
            else issueStatus = "ISSUE_AUTHORIZED_PENDING_ACTUAL_NO_REAL_AUTH";
        }
        if (req.Intent == LdmIntent.Authenticity)
            authStatus = req.OfficialSupportConfirmed ? "AUTHENTICITY_PATH_GUIDANCE_ONLY" : "AUTHENTICITY_NOT_PERFORMED_OFFICIAL_UNCONFIRMED";

        steps.Add($"필지 후보 {req.Parcels.Count}건 지도 추출 후보 · 조회/저장/발급/진위 상태 별도 · 조회 결과 공식 증명서 표기 금지 · 합성 문서 발급 표지 금지.");
        steps.Add($"조회={queryStatus} · 저장={saveStatus} · 발급={issueStatus} · 진위={authStatus} · 실제 민원/인증 미실행 · 인증정보 저장 금지 · 민감정보 최소화.");

        diag.Add("PROVIDER_API_RIGHTS=UNRESOLVED: 실 지적도/토지대장 provider API·권한·자동발급 지원 미확정·권한 미확인 API 미수행·성공 단정 금지.");
        diag.Add("OFFICIAL_PATH_GUIDANCE_NOT_ISSUE_SUCCESS: 공식 경로 안내와 실제 증명서 발급 성공 분리.");
        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-281 LandMap PROVENANCE]");
        sb.AppendLine("parcels=" + req.Parcels.Count + " map_candidates=" + candidates.Count);
        sb.AppendLine("query_save_issue_authenticity_separate=TRUE");
        sb.AppendLine("issue_requires_official_and_rights=TRUE");
        sb.AppendLine("query_result_not_official_certificate=TRUE");
        sb.AppendLine("synthetic_doc_no_issue_cover=TRUE");
        sb.AppendLine("no_auth_info_stored=TRUE");
        sb.AppendLine("no_save_without_rights=TRUE");
        sb.AppendLine("real_civil_auth_not_executed=TRUE");
        sb.AppendLine("sensitive_info_minimized=TRUE");
        sb.AppendLine("official_guidance_not_issue_success=TRUE");
        sb.AppendLine("reuse=TECH-LANDDOC-001");
        sb.AppendLine("provider_api_rights=UNRESOLVED evidence=INHERITED_ONLY");
        var receipt = "[G-281 LandMap RECEIPT]\nquery=" + queryStatus + "\nsave=" + saveStatus + "\nissue=" + issueStatus + "\nauthenticity=" + authStatus + "\nno_auth_stored=TRUE\nsensitive_minimized=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new LdmResult(steps, errors, candidates, queryStatus, saveStatus, issueStatus, authStatus, true, true, diag, sb.ToString(), receipt);
    }

    private static LdmResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(조회/저장/발급/진위 미수행·인증정보 미저장).");
        return new LdmResult(steps, errors, Array.Empty<LdmMapCandidate>(), "", "", "", "", true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}