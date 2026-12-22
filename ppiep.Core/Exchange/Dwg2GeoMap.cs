using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public enum DgmMode { Unset, Plan, Transmit, Display }

public sealed record DgmObject(string Id, string Kind, double X, double Y, double Z, string Style, bool Supported, bool InScope);

public sealed record DgmRequest(
    IReadOnlyList<DgmObject> Objects,
    string Crs, double CurveTolerance,
    DgmMode Mode, bool TransmitConsent, bool TransmitApiConfirmed,
    string ExpectedRevision, string ActualRevision);

public sealed record DgmFeature(string CadId, string ExternalFeatureId, string Kind, string Outcome);
public sealed record DgmLoss(string CadId, string LossKind, string Detail);

public sealed record DgmResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<DgmFeature> Features,
    IReadOnlyList<DgmLoss> Losses,
    string PayloadState, string TransmitState, string DisplayState,
    bool OriginalPreserved, bool OutputTransmitDistinct,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class Dwg2GeoMapEngine
{
    public static DgmResult Run(DgmRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == DgmMode.Unset) errors.Add("MODE_REQUIRED: PLAN/TRANSMIT/DISPLAY 명시(로컬 payload/전송/표시 분리·자동 채택 금지).");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS_REQUIRED: 좌표계 명시.");
        if (req.CurveTolerance <= 0) errors.Add("TOLERANCE_REQUIRED: 곡선 근사 공차 양수 명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (req.Objects.Count == 0) errors.Add("EMPTY_OBJECTS: 선택 객체 부재 — 무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        foreach (var o in req.Objects)
            if (!o.InScope)
            {
                errors.Add($"SCOPE_EXCEEDED: 객체 '{o.Id}' 사용자 선택 전송 범위 초과 — 무변경.");
                return Refused(steps, errors, diag);
            }

        var features = new List<DgmFeature>();
        var losses = new List<DgmLoss>();
        int idx = 0;
        foreach (var o in req.Objects)
        {
            idx++;
            string extId = "KAKAO_F" + idx.ToString();
            if (!o.Supported)
            {
                losses.Add(new DgmLoss(o.Id, "UNSUPPORTED_GEOMETRY", o.Kind + " 미지원 곡선/형상 — 표현 손실"));
                features.Add(new DgmFeature(o.Id, extId, o.Kind, "LOSS_RECORDED"));
                continue;
            }
            if (o.Z != 0) losses.Add(new DgmLoss(o.Id, "Z_LOSS", "Z=" + o.Z.ToString("0.###") + " 2D 지도 표현 손실"));
            if (!string.IsNullOrEmpty(o.Style)) losses.Add(new DgmLoss(o.Id, "STYLE_LOSS", "스타일 '" + o.Style + "'' 표현 손실"));
            features.Add(new DgmFeature(o.Id, extId, o.Kind, "MAPPED"));
        }
        steps.Add($"PLAN: 허용 객체 {features.Count}개 변환 · CAD ID→외부 feature ID 매핑 · 곡선 공차 {req.CurveTolerance} · 손실 {losses.Count}건 기록 · 원도면 보존.");

        string payloadState = "LOCAL_PAYLOAD_READY";
        string transmitState = "NOT_TRANSMITTED";
        string displayState = "NOT_DISPLAYED";

        if (req.Mode == DgmMode.Transmit)
        {
            if (!req.TransmitConsent)
            {
                transmitState = "CONSENT_REQUIRED";
                errors.Add("TRANSMIT_CONSENT_REQUIRED: 전송 동의 부재 — 보류(로컬 payload만).");
            }
            else if (!req.TransmitApiConfirmed)
            {
                transmitState = "API_UNCONFIRMED";
                errors.Add("TRANSMIT_API_UNCONFIRMED: 외부 지도 객체 전송 API/권리 미확정 — 보류(성공 단정 금지).");
            }
            else
            {
                transmitState = "TRANSMITTED";
                steps.Add("TRANSMIT: 동의+API 확인 → 전송(범위 내 payload만).");
            }
        }
        else if (req.Mode == DgmMode.Display)
        {
            displayState = "DISPLAY_CONFIRMED";
            steps.Add("DISPLAY: 표시 확인(전송과 분리).");
        }

        diag.Add("KAKAO_MAP_TRANSMIT_API=UNRESOLVED: 외부 지도 객체 전송 API 제공 여부/권리 미확정(보류·실호출 검증 필요).");
        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-255 Dwg2GeoMap PROVENANCE]");
        sb.AppendLine("mode=" + req.Mode + " crs=" + req.Crs + " features=" + features.Count + " losses=" + losses.Count);
        sb.AppendLine("explicit_transmit_scope=TRUE");
        sb.AppendLine("scope_exceeded_rejected=TRUE");
        sb.AppendLine("original_drawing_preserved=TRUE");
        sb.AppendLine("curve_z_style_loss_recorded=TRUE");
        sb.AppendLine("output_transmission_distinct=TRUE");
        sb.AppendLine("cad_id_to_external_feature_id=TRUE");
        sb.AppendLine("transmit_api_unconfirmed_hold=TRUE");
        sb.AppendLine("host_kakao_transmit_api=UNRESOLVED evidence=INHERITED_ONLY");
        var receipt = "[G-255 Dwg2GeoMap RECEIPT]\nmode=" + req.Mode + "\npayload=" + payloadState + "\ntransmit=" + transmitState + "\ndisplay=" + displayState + "\noriginal_preserved=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_TRANSMIT";
        return new DgmResult(steps, errors, features, losses, payloadState, transmitState, displayState, true, true, diag, sb.ToString(), receipt);
    }

    private static DgmResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(payload/전송 미적용·원도면 보존).");
        return new DgmResult(steps, errors, Array.Empty<DgmFeature>(), Array.Empty<DgmLoss>(), "NONE", "NOT_TRANSMITTED", "NOT_DISPLAYED", true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}