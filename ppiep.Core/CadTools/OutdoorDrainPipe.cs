using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum OdrDiameterKind { DN, ID, OD, UNKNOWN }
public enum OdrDistanceMetric { PLANAR_2D, SPATIAL_3D }

public sealed record OdrPoint(double X, double Y, double Z);
public sealed record OdrDiameter(double ValueMm, OdrDiameterKind Kind, string RawText);
public sealed record OdrCandidate(string Id, OdrPoint Point);

public sealed record OdrRequest(
    string ExpectedRevision, string ActualRevision, IReadOnlyList<OdrPoint> Curve,
    OdrDiameter MainDiameter, OdrDiameter BranchDiameter, string ReceivingType,
    OdrDistanceMetric DistanceMetric, OdrPoint StationPoint, OdrPoint PlacementPoint,
    string StyleName, IReadOnlyList<string> KnownStyles,
    IReadOnlyList<OdrCandidate> BranchCandidates, string ConfirmedCandidateId,
    bool AllowRawDiameterTextOnly);

public sealed record OdrLabelPlan(string Text, string Style, bool RawTextOnly, string Reason);
public sealed record OdrConnectionPlan(OdrPoint From, OdrPoint To, double Length, OdrDistanceMetric Metric);

public sealed record OdrResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, OdrConnectionPlan? Connection, OdrLabelPlan? Label,
    IReadOnlyList<OdrCandidate> Candidates, bool ConnectionConfirmed, double CurveLength,
    bool RawTextPreserved, bool StyleApplied, bool PhysicalConnectionConfirmed,
    string Manifest, string Provenance, string Receipt);

public static class OutdoorDrainPipeEngine
{
    public static OdrResult Run(OdrRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var curve = req.Curve ?? new List<OdrPoint>();
        var candidates = req.BranchCandidates ?? new List<OdrCandidate>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_ROUTE: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (curve.Count < 2) errors.Add("ZERO_LENGTH: 곡선 정점 2개 미만 — 연결 대상 불명.");
        if (string.IsNullOrWhiteSpace(req.StyleName) || (req.KnownStyles != null && req.KnownStyles.Count > 0
            && !req.KnownStyles.Contains(req.StyleName)))
            errors.Add($"UNKNOWN_STYLE: style '{req.StyleName}' 미등록 — 임의 style 생성 금지.");

        double curveLen = 0;
        if (curve.Count >= 2)
            for (int i = 1; i < curve.Count; i++) curveLen += Dist(curve[i - 1], curve[i], req.DistanceMetric);
        if (curve.Count >= 2 && curveLen <= 1e-9) errors.Add("ZERO_LENGTH: 곡선 길이 0 — 연결선 생성 불가.");

        var mainD = req.MainDiameter ?? new OdrDiameter(double.NaN, OdrDiameterKind.UNKNOWN, "");
        var branchD = req.BranchDiameter ?? new OdrDiameter(double.NaN, OdrDiameterKind.UNKNOWN, "");
        bool mainUnknown = mainD.Kind == OdrDiameterKind.UNKNOWN;
        bool branchUnknown = branchD.Kind == OdrDiameterKind.UNKNOWN;
        if ((mainUnknown || branchUnknown) && !req.AllowRawDiameterTextOnly)
            errors.Add("UNKNOWN_DIAMETER_KIND: 구경 kind 미확정(DN/ID/OD 아님) — 정규화 표시 금지(raw 텍스트 전용 허용 옵션 필요).");

        bool confirmed = !string.IsNullOrWhiteSpace(req.ConfirmedCandidateId);
        if (candidates.Count > 1 && !confirmed)
            errors.Add($"AMBIGUOUS_CONNECTION: 분기 후보 {candidates.Count}건 중 확정이 없음 — 후보와 확정은 분리 선택.");
        if (confirmed && !candidates.Any(c => c.Id == req.ConfirmedCandidateId))
            errors.Add($"AMBIGUOUS_CONNECTION: 확정 후보 '{req.ConfirmedCandidateId}'가 후보 목록에 없음.");

        steps.Add("PLACEMENT_POINT_DECLARED: 라벨 배치점 " + req.PlacementPoint.X.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "," + req.PlacementPoint.Y.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " — 지정 위치 사용(임의 재배치 금지).");
        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(곡선·구경 kind·분기 확정·style 확인).");
            return new OdrResult(steps, errors, null, null, candidates, false, curveLen, true, false, false,
                "", "result=REFUSED no_change=TRUE", "");
        }

        var target = confirmed ? candidates.First(c => c.Id == req.ConfirmedCandidateId).Point : req.StationPoint;
        double connLen = Dist(req.StationPoint, target, req.DistanceMetric);
        if (connLen <= 1e-9)
        {
            errors.Add("ZERO_LENGTH: 측점과 연결 대상이 동일 위치 — 연결선 길이 0.");
            return new OdrResult(steps, errors, null, null, candidates, false, curveLen, true, false, false,
                "", "result=REFUSED no_change=TRUE", "");
        }

        string labelText;
        bool rawOnly = false;
        string reason;
        if (mainUnknown || branchUnknown)
        {
            rawOnly = true;
            var rawMain = string.IsNullOrEmpty(mainD.RawText) ? "(미지정)" : mainD.RawText;
            var rawBranch = string.IsNullOrEmpty(branchD.RawText) ? "(미지정)" : branchD.RawText;
            labelText = rawMain + "/" + rawBranch;
            reason = "UNKNOWN_DIAMETER_KIND → raw 텍스트만 표시(정규화 금지)";
        }
        else
        {
            labelText = $"{mainD.Kind} {mainD.ValueMm.ToString("0.###", CultureInfo.InvariantCulture)} / " +
                        $"{branchD.Kind} {branchD.ValueMm.ToString("0.###", CultureInfo.InvariantCulture)}";
            reason = "kind 확정(DN/ID/OD) 정규화 표시";
        }

        var connection = new OdrConnectionPlan(req.StationPoint, target, connLen, req.DistanceMetric);
        var label = new OdrLabelPlan(labelText, req.StyleName, rawOnly, reason);

        steps.Add($"옥외배관(CREATE) · 곡선 길이 {curveLen:F3}({req.DistanceMetric}) · 측점→연결 {connLen:F3} · 받이 '{req.ReceivingType}'.");
        steps.Add($"분기 후보 {candidates.Count}건 · 확정 {(confirmed ? req.ConfirmedCandidateId : "미확정(후보 병기)")} — 후보와 확정 분리 기록.");
        steps.Add($"라벨 '{labelText}' style '{req.StyleName}' · raw 전용={rawOnly} ({reason}).");
        steps.Add("물리 연결/수량/BIM 확정 없음 · 원본 보존 · 관경 의미·연결 위치/방향·받이 유형 대응 UNKNOWN.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-117 옥외배관 PROVENANCE]");
        prov.AppendLine("distance_metric_explicit=TRUE");
        prov.AppendLine("branch_candidates_separated_from_confirmed_connection=TRUE");
        prov.AppendLine("unknown_diameter_kind_raw_text_only=TRUE");
        prov.AppendLine("physical_connection_confirmed=FALSE");
        prov.AppendLine("original_preserved=TRUE");
        prov.AppendLine("reuse=TECH-BIM-001|TECH-HOST-001|TECH-TRACE-DIST-001|TECH-UNIT-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-117.md 로컬 미존재)");

        var manifest = "[OUTDOORDRAIN MANIFEST]\ncurve_len=" + curveLen.ToString("F3", CultureInfo.InvariantCulture) +
            "\nmetric=" + req.DistanceMetric + "\nconn_len=" + connLen.ToString("F3", CultureInfo.InvariantCulture) +
            "\nmain=" + mainD.RawText + "(" + mainD.Kind + ")" +
            "\nbranch=" + branchD.RawText + "(" + branchD.Kind + ")" +
            "\nreceiving=" + req.ReceivingType + "\nstyle=" + req.StyleName +
            "\ncandidates=" + candidates.Count + "\nconfirmed=" + (confirmed ? req.ConfirmedCandidateId : "");

        var receipt = "[G-117 옥외배관 RECEIPT]\nplanned_lines=1\nplanned_labels=1" +
            "\nwrite_scope=NEW_OUTDOOR_CONNECTION_LINES_AND_LABELS_ONLY\nphysical_connection=FALSE" +
            "\nraw_diameter_text_only=" + (rawOnly ? "TRUE" : "FALSE") +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_CREATE";

        return new OdrResult(steps, errors, connection, label, candidates, confirmed, curveLen,
            true, true, false, manifest, prov.ToString(), receipt);
    }

    private static double Dist(OdrPoint a, OdrPoint b, OdrDistanceMetric metric)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return metric == OdrDistanceMetric.PLANAR_2D
            ? Math.Sqrt(dx * dx + dy * dy)
            : Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}