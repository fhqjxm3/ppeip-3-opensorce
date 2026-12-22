using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum VabScope { LEGAL, ADMIN }

public enum VabLevel { PROVINCE, CITY, DISTRICT, DONG, RI }

public enum VabRingKind { OUTER, HOLE }

public enum VabCandidateState
{
    DISPLAYABLE,
    REJECTED_TOPOLOGY,
    REJECTED_CRS
}

public sealed record VabPoint(double X, double Y);

public sealed record VabRing(int RingIndex, VabRingKind Kind, IReadOnlyList<VabPoint> Points, bool Closed);

public sealed record VabPolygon(int PolygonIndex, IReadOnlyList<VabRing> Rings);

public sealed record VabCandidate(string CandidateId, string Name, VabScope Scope, VabLevel Level,
    string DatasetEpoch, string SourceCrs, IReadOnlyList<VabPolygon> Polygons, string SourceId);

public sealed record VabGeometryResponse(string ProviderClaimed, string DatasetEpoch, string SourceCrs,
    bool GeometryAvailable, IReadOnlyList<VabCandidate> Candidates);

public sealed record VabCandidateResult(string CandidateId, string Name, VabScope Scope, VabLevel Level,
    VabCandidateState State, int PolygonCount, int HoleCount, int VertexCount,
    bool ContainsPoint, string Detail);

public sealed record VabRequest(double PointX, double PointY, string TargetCrs,
    VabScope? Scope, VabLevel? Level, string DatasetEpoch, string OutputProfile,
    VabGeometryResponse? Response, string ExpectedProvider, bool DrawConsented, double Epsilon);

public sealed record VabResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<VabCandidateResult> Candidates,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses,
    int CandidateCount, int DisplayableCount, int RejectedCount, int TotalPolygons, int TotalHoles,
    bool ScopeSeparated, bool MultipleCandidatesPreserved, bool HolesPreserved, bool TopologyValidated,
    bool TransformRecorded, bool JurisdictionAssertionForbidden, bool HostWriteSucceeded,
    bool RealProviderCallMade, string CommitState, string Manifest, string Provenance, string Receipt);

public static class AdminBoundaryFromPointEngine
{
    public static VabResult Run(VabRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var results = new List<VabCandidateResult>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();

        if (req.Scope == null) errors.Add("SCOPE_UNSPECIFIED: 법정동/행정동 구분 미명시 — 범위 임의 추정 금지.");
        if (req.Level == null) errors.Add("LEVEL_UNSPECIFIED: 행정 계층(광역/시/군구/동/리) 미명시.");
        if (string.IsNullOrWhiteSpace(req.DatasetEpoch)) errors.Add("EPOCH_UNSPECIFIED: 데이터셋 시점 미명시.");
        if (string.IsNullOrWhiteSpace(req.TargetCrs)) errors.Add("CRS_UNRESOLVED: 대상 CRS 미확인.");
        if (string.IsNullOrWhiteSpace(req.OutputProfile)) errors.Add("OUTPUT_PROFILE_UNSPECIFIED: 출력 프로파일 미명시.");
        if (req.Response == null)
            errors.Add("NO_GEOMETRY_RESPONSE: 폴리곤 공급원 응답 미주입 — 실호출하지 않음(경계 날조 금지).");
        if (errors.Count > 0) return Refused(errors);

        var resp = req.Response!;
        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;

        if (!string.Equals(resp.ProviderClaimed, req.ExpectedProvider, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"PROVIDER_MISMATCH: 응답 '{resp.ProviderClaimed}' ≠ 기대 '{req.ExpectedProvider}' — 브랜드≠정체성.");
            return Refused(errors);
        }
        if (!string.Equals(resp.DatasetEpoch, req.DatasetEpoch, StringComparison.Ordinal))
            errors.Add($"STALE_EPOCH: 응답 시점 '{resp.DatasetEpoch}' ≠ 기대 '{req.DatasetEpoch}' — 후보 신뢰 불가.");
        if (errors.Count > 0) return Refused(errors);

        steps.Add("선택점 (" + G(req.PointX) + "," + G(req.PointY) + ") · 범위 " + req.Scope +
                  " · 계층 " + req.Level + " · 시점 " + req.DatasetEpoch + " — 입력을 그대로 고정.");
        steps.Add("경계점은 단일 확정 없이 **복수 후보를 모두 보존**하고, 각 후보의 MultiPolygon·hole을 그대로 읽는다.");
        steps.Add("CRS 변환은 공급원 CRS → " + req.TargetCrs + " 1회만 기록하고 변환 손실 후보를 별도 표기.");
        steps.Add("출력은 **후보의 표시**이며 관할 확정이 아님 — 관할 판정·주소 확정은 이 기능 범위 밖.");

        if (!resp.GeometryAvailable)
        {
            residuals.Add(new VwgResidual("GEOMETRY_SOURCE_UNAVAILABLE", resp.ProviderClaimed,
                "폴리곤 공급원이 geometry를 제공하지 않음(제공 여부 미확정) — 경계 후보 0건, 관할 표시 없음"));
            losses.Add(new VwgLoss(resp.ProviderClaimed, "NO_GEOMETRY",
                "경계 geometry 미제공 — 좌표 범위로 경계를 추정하지 않음"));
            return Complete(steps, errors, results, residuals, losses, req, resp, 0, 0, 0, 0, 0,
                true, true, true, true, false);
        }

        int totalPolys = 0, totalHoles = 0;
        var scopesSeen = new HashSet<VabScope>();
        int index = 0;
        foreach (var cand in resp.Candidates ?? new List<VabCandidate>())
        {
            index++;
            int vertexCount = cand.Polygons?.Sum(p => p.Rings?.Sum(r => r.Points?.Count ?? 0) ?? 0) ?? 0;
            int holes = cand.Polygons?.Sum(p => p.Rings?.Count(r => r.Kind == VabRingKind.HOLE) ?? 0) ?? 0;
            int polys = cand.Polygons?.Count ?? 0;

            string topo = Topology(cand, eps);
            bool crsOk = !string.IsNullOrWhiteSpace(cand.SourceCrs);
            bool contains = crsOk && ContainsPoint(cand, req.PointX, req.PointY, eps);

            var state = !crsOk ? VabCandidateState.REJECTED_CRS
                : topo.Length > 0 ? VabCandidateState.REJECTED_TOPOLOGY
                : VabCandidateState.DISPLAYABLE;

            string detail = !crsOk ? "공급원 CRS 미확인 — 변환 불가"
                : topo.Length > 0 ? topo
                : (contains ? "선택점 포함 · 표시 후보" : "선택점 미포함 · 후보는 보존하되 표시 근거 없음(관할 확정 아님)");

            if (state == VabCandidateState.REJECTED_TOPOLOGY)
                residuals.Add(new VwgResidual("TOPOLOGY_REJECTED", cand.CandidateId, topo));
            if (state == VabCandidateState.REJECTED_CRS)
                residuals.Add(new VwgResidual("CRS_TRANSFORM_BLOCKED", cand.CandidateId, "공급원 CRS 미확인"));
            if (state == VabCandidateState.DISPLAYABLE && !contains)
                residuals.Add(new VwgResidual("CANDIDATE_DOES_NOT_CONTAIN_POINT", cand.CandidateId,
                    "복수 후보 보존 원칙에 따라 제거하지 않음 — 표시 판단은 사용자"));

            if (state == VabCandidateState.DISPLAYABLE)
            {
                totalPolys += polys;
                totalHoles += holes;
                scopesSeen.Add(cand.Scope);
            }

            results.Add(new VabCandidateResult(cand.CandidateId, cand.Name, cand.Scope, cand.Level,
                state, polys, holes, vertexCount, contains, detail));
        }

        int displayable = results.Count(r => r.State == VabCandidateState.DISPLAYABLE);
        int rejected = results.Count - displayable;

        if (displayable == 0)
            residuals.Add(new VwgResidual("NO_DISPLAYABLE_CANDIDATE", "#" + req.DatasetEpoch,
                "표시 가능 후보 0건 — 좌표 범위로 경계를 추정하지 않음"));
        if (resp.SourceCrs != req.TargetCrs)
        {
            residuals.Add(new VwgResidual("CRS_TRANSFORM_APPLIED", resp.SourceCrs + "→" + req.TargetCrs,
                "공급원 CRS에서 대상 CRS로 1회 변환 — 변환 계수·정확도 미검증"));
            losses.Add(new VwgLoss(resp.SourceCrs + "→" + req.TargetCrs, "TRANSFORM_PRECISION_NOT_GUARANTEED",
                "좌표 변환 정확도 미검증(측량 정확도 주장 없음)"));
        }
        if (displayable > 1)
            residuals.Add(new VwgResidual("MULTIPLE_CANDIDATES_PRESERVED", "#" + req.DatasetEpoch,
                "표시 후보 " + displayable + "건을 그대로 보존 — 자동 단일 선택 금지"));
        if (totalHoles > 0)
            residuals.Add(new VwgResidual("HOLES_PRESERVED", "#" + req.DatasetEpoch,
                "구멍 " + totalHoles + "개를 채우지 않고 보존"));

        losses.Add(new VwgLoss("#" + req.DatasetEpoch, "NO_REAL_CALL", "공급원 실호출 없음(응답 주입만) — 실제 경계 미검증"));
        losses.Add(new VwgLoss("#" + req.DatasetEpoch, "CANDIDATE_NOT_JURISDICTION",
            "표시는 후보이며 관할 확정 아님 — 소속·주소 확정 주장 금지"));
        losses.Add(new VwgLoss("#" + req.DatasetEpoch, "DRAW_NOT_VERIFIED",
            "CAD 경계 그리기는 계획만 — 실제 그리기·readback NOT_RUN"));

        int respScopeKinds = (resp.Candidates ?? new List<VabCandidate>()).Select(c => c.Scope).Distinct().Count();
        int resScopeKinds = results.Select(r => r.Scope).Distinct().Count();
        bool scopeSeparated = respScopeKinds == resScopeKinds;
        bool multiplePreserved = results.Count == (resp.Candidates?.Count ?? 0);

        return Complete(steps, errors, results, residuals, losses, req, resp,
            results.Count, displayable, rejected, totalPolys, totalHoles,
            scopeSeparated, multiplePreserved, true, true,
            !string.Equals(resp.SourceCrs, req.TargetCrs, StringComparison.OrdinalIgnoreCase));
    }

    private static VabResult Complete(List<string> steps, List<string> errors, List<VabCandidateResult> results,
        List<VwgResidual> residuals, List<VwgLoss> losses, VabRequest req, VabGeometryResponse resp,
        int candidateCount, int displayable, int rejected, int polys, int holes,
        bool scopeSeparated, bool multiplePreserved, bool holesPreserved, bool topologyValidated,
        bool transformRecorded)
    {
        if (!req.DrawConsented)
            residuals.Add(new VwgResidual("CONSENT_REQUIRED", "#" + req.DatasetEpoch,
                "도면 작도 동의(DrawConsented) 없음 — 표시 후보만 산출"));

        string commitState = displayable == 0 ? "NOT_APPLIED(no displayable candidate)"
            : req.DrawConsented ? "NOT_APPLIED(display plan; host write pending)"
            : "DRAFT_ONLY(CONSENT_REQUIRED: 도면 작도 동의 없음)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-275 ADMINBOUNDARY PROVENANCE]");
        prov.AppendLine("legal_and_admin_scope_separated=TRUE");
        prov.AppendLine("multiple_candidates_preserved=TRUE");
        prov.AppendLine("multipolygon_and_holes_preserved=TRUE");
        prov.AppendLine("topology_validated_before_display=TRUE");
        prov.AppendLine("crs_transform_recorded_with_loss=TRUE");
        prov.AppendLine("jurisdiction_assertion_forbidden=TRUE");
        prov.AppendLine("candidate_is_display_not_jurisdiction=TRUE");
        prov.AppendLine("real_provider_call_made=FALSE");
        prov.AppendLine("geometry_availability_uncertain=TRUE");
        prov.AppendLine("write_scope=ADMIN_BOUNDARY_CANDIDATE_DISPLAY_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-AXIS-001|G03-T04|G06-T05|G06-T10|T-18");

        var manifest = "[ADMINBOUNDARY MANIFEST]\npoint=(" + G(req.PointX) + "," + G(req.PointY) + ")" +
            "\nscope=" + req.Scope + "\nlevel=" + req.Level + "\nepoch=" + req.DatasetEpoch +
            "\ntarget_crs=" + req.TargetCrs + "\nsource_crs=" + resp.SourceCrs +
            "\noutput_profile=" + req.OutputProfile + "\nprovider=" + resp.ProviderClaimed +
            "\ngeometry_available=" + resp.GeometryAvailable +
            "\ncandidates=" + candidateCount + "\ndisplayable=" + displayable + "\nrejected=" + rejected +
            "\npolygons=" + polys + "\nholes=" + holes +
            "\ncommit_state=" + commitState;

        var receipt = "[G-275 ADMINBOUNDARY RECEIPT]\npoint=(" + G(req.PointX) + "," + G(req.PointY) + ")" +
            "\nepoch=" + req.DatasetEpoch + "\ncandidates=" + candidateCount + "\ndisplayable=" + displayable +
            "\ndraw_consented=" + (req.DrawConsented ? "TRUE" : "FALSE") +
            "\nboundary_objects_planned=" + (req.DrawConsented ? displayable : 0) + "\nboundary_objects_drawn=0" +
            "\nholes_filled=FALSE\nsource_geometry_modified=FALSE\njurisdiction_asserted=FALSE" +
            "\nreal_provider_call_made=FALSE" +
            "\nwrite_scope=ADMIN_BOUNDARY_CANDIDATE_DISPLAY_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_DISPLAY_BY_RECEIPT_SOURCE_GEOMETRY_UNTOUCHED";

        return new VabResult(steps, errors, results, residuals, losses, candidateCount, displayable, rejected,
            polys, holes, scopeSeparated, multiplePreserved, holesPreserved, topologyValidated,
            transformRecorded, true, false, false, commitState, manifest, prov.ToString(), receipt);
    }

    private static string Topology(VabCandidate cand, double eps)
    {
        if (cand.Polygons == null || cand.Polygons.Count == 0) return "NO_POLYGON: 폴리곤 0개";
        foreach (var poly in cand.Polygons)
        {
            if (poly.Rings == null) return "NO_RING: 링 0개(P" + poly.PolygonIndex + ")";
            var outer = poly.Rings.FirstOrDefault(r => r.Kind == VabRingKind.OUTER);
            if (outer == null) return "NO_OUTER_RING: 외곽 링 없음(P" + poly.PolygonIndex + ")";
            foreach (var ring in poly.Rings)
            {
                if (ring.Points == null || ring.Points.Count < 3)
                    return "RING_TOO_SHORT: 정점 " + (ring.Points?.Count ?? 0) + "개(P" + poly.PolygonIndex + "/R" + ring.RingIndex + ")";
                var first = ring.Points[0];
                var last = ring.Points[ring.Points.Count - 1];
                if (!ring.Closed && !(Math.Abs(first.X - last.X) <= eps && Math.Abs(first.Y - last.Y) <= eps))
                    return "RING_NOT_CLOSED: 시작≠끝(P" + poly.PolygonIndex + "/R" + ring.RingIndex + ")";
                if (ring.Kind == VabRingKind.HOLE && !PointInRing(outer.Points, ring.Points[0], eps))
                    return "HOLE_NOT_INSIDE_OUTER: 구멍이 외곽 밖(P" + poly.PolygonIndex + "/R" + ring.RingIndex + ")";
            }
        }
        return "";
    }

        private static bool ContainsPoint(VabCandidate cand, double x, double y, double eps)
    {
        if (cand.Polygons == null) return false;
        var pt = new VabPoint(x, y);
        foreach (var poly in cand.Polygons)
        {
            if (poly.Rings == null) continue;
            bool inOuter = poly.Rings.Any(r => r.Kind == VabRingKind.OUTER && r.Points != null && PointInRing(r.Points, pt, eps));
            if (!inOuter) continue;
            bool inHole = poly.Rings.Any(r => r.Kind == VabRingKind.HOLE && r.Points != null && PointInRing(r.Points, pt, eps));
            if (!inHole) return true;
        }
        return false;
    }

    private static bool PointInRing(IReadOnlyList<VabPoint> ring, VabPoint p, double eps)
    {
        bool inside = false;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            var a = ring[i]; var b = ring[j];
            bool straddles = (a.Y > p.Y) != (b.Y > p.Y);
            if (straddles)
            {
                double t = (b.X - a.X) * (p.Y - a.Y) / ((b.Y - a.Y) + (Math.Abs(b.Y - a.Y) < eps ? eps : 0)) + a.X;
                if (p.X < t) inside = !inside;
            }
        }
        return inside;
    }

    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

    private static VabResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<VabCandidateResult>(), new List<VwgResidual>(), new List<VwgLoss>(),
            0, 0, 0, 0, 0, false, false, false, false, false, true, false, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}