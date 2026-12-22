using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum ZpdMode { QUERY, LOCATE, CREATE }

public sealed record ZpdPoint(double X, double Y);
public sealed record ZpdRow(string RowKey, string LinkId, bool GeometryAvailable,
    bool EndpointsResolved, IReadOnlyList<ZpdPoint> Geometry, bool GraphPreviewAvailable);

public sealed record ZpdMatch(string RowKey, string LinkId, string Status, int PointCount, string Detail);
public sealed record ZpdRenderPlan(string RowKey, string LinkId, string Lineage, string Detail);
public sealed record ZpdLoss(string RowKey, string Kind, string Detail);

public sealed record ZpdRequest(
    string ExpectedViewRevision, string ViewRevision,
    IReadOnlyList<string> KnownLinkIds, IReadOnlyList<ZpdRow> Rows,
    bool RenderIntentExplicit, ZpdMode Mode, bool CreateConsented);

public sealed record ZpdResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<ZpdMatch> Matches,
    IReadOnlyList<ZpdRenderPlan> RenderPlans, IReadOnlyList<ZpdLoss> Losses,
    bool ViewportResolved, double MinX, double MinY, double MaxX, double MaxY,
    int CadObjectCountDelta, bool NavigationOnlyNoGeometry, bool UnresolvedEndpointsNoInferredLine,
    bool ViewAndRenderSeparate, string ViewportReceipt, string RenderReceipt,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class ZoomPipeDrawEngine
{
    public static ZpdResult Run(ZpdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var matches = new List<ZpdMatch>();
        var renders = new List<ZpdRenderPlan>();
        var losses = new List<ZpdLoss>();
        var rows = req.Rows ?? new List<ZpdRow>();
        var known = new HashSet<string>(req.KnownLinkIds ?? new List<string>(), StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(req.ExpectedViewRevision) || req.ViewRevision != req.ExpectedViewRevision)
            errors.Add($"STALE_VIEW: view revision '{req.ViewRevision}' ≠ '{req.ExpectedViewRevision}' — 재선택 필요.");
        if (rows.Count == 0) errors.Add("NO_MATCH: 선택 row 없음.");
        if (req.Mode == ZpdMode.CREATE && !req.RenderIntentExplicit)
            errors.Add("UNSUPPORTED: render 의도 미명시 — navigation과 drawing 생성을 분리해야 함.");
        if (req.Mode == ZpdMode.CREATE && !req.CreateConsented)
            errors.Add("CREATE_CONSENT_REQUIRED: 관로 표시 생성은 명시 동의 필요.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        int extentPoints = 0;
        int matched = 0;

        foreach (var r in rows)
        {
            if (r == null) continue;
            string rowKey = r.RowKey ?? "";
            string linkId = r.LinkId ?? "";
            if (string.IsNullOrWhiteSpace(linkId))
            {
                matches.Add(new ZpdMatch(rowKey, "", "NO_MATCH", 0, "선택 row에 bound link ID 없음"));
                losses.Add(new ZpdLoss(rowKey, "NO_MATCH", "link ID 미바인딩"));
                continue;
            }
            if (known.Count > 0 && !known.Contains(linkId))
            {
                matches.Add(new ZpdMatch(rowKey, linkId, "UNRESOLVED_LINK", 0, "link ID 매핑에 없음 — 추론 금지"));
                losses.Add(new ZpdLoss(rowKey, "UNRESOLVED_LINK", "매핑에 없는 link ID"));
                continue;
            }
            var geo = r.Geometry ?? new List<ZpdPoint>();
            if (!r.GeometryAvailable)
            {
                string st = geo.Count > 0 || r.GraphPreviewAvailable ? "UNKNOWN_GEOMETRY" : "MISSING_GEOMETRY";
                matches.Add(new ZpdMatch(rowKey, linkId, st, geo.Count,
                    st == "UNKNOWN_GEOMETRY" ? "CAD geometry 미확인 — graph geometry로 preview 후보만" : "geometry 없음 — 생성 금지"));
                losses.Add(new ZpdLoss(rowKey, st, st == "UNKNOWN_GEOMETRY" ? "preview 후보만(영구 생성 금지)" : "좌표 미확인 — 생성 금지"));
                continue;
            }

            matched++;
            foreach (var p in geo)
            {
                if (p == null) continue;
                minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y);
                extentPoints++;
            }

            if (!r.EndpointsResolved)
            {
                matches.Add(new ZpdMatch(rowKey, linkId, "ENDPOINTS_UNRESOLVED", geo.Count,
                    "endpoint 미해결 — 추론 선 금지(표시 생성 제외)"));
                losses.Add(new ZpdLoss(rowKey, "ENDPOINTS_UNRESOLVED", "unresolved endpoints — 추론 선 금지"));
                continue;
            }

            matches.Add(new ZpdMatch(rowKey, linkId, "MATCHED", geo.Count, "유효 CAD geometry 확보"));
            if (req.Mode == ZpdMode.CREATE)
                renders.Add(new ZpdRenderPlan(rowKey, linkId,
                    "CAD:" + linkId + "@" + req.ViewRevision + "/ROW:" + rowKey,
                    "persistent render 계획(명시 의도) — zoom receipt와 별개"));
        }

        bool viewportOk = extentPoints > 0;
        if (!viewportOk)
            errors.Add(matched == 0
                ? "NO_MATCH: 매칭된 관로가 없어 줌 범위를 만들 수 없음."
                : "VIEW_FAILED: 유효 CAD geometry 좌표가 없어 extents 산출 실패(좌표 미확인 시 표시 생성 금지).");

        int delta = req.Mode == ZpdMode.CREATE ? renders.Count : 0;

        steps.Add($"Zoom_PipeDraw({req.Mode}) · 선택 row {rows.Count} · view rev {req.ViewRevision} · 매칭 {matched}.");
        steps.Add("선택 row의 **bound link ID**로만 CAD geometry를 조회하고, 매핑에 없으면 UNRESOLVED_LINK로 중단.");
        steps.Add("**navigation receipt(viewport)와 persistent render plan은 별개** — zoom은 도면 객체를 만들지 않음.");
        steps.Add("geometry 미확인 시 **graph geometry는 preview 후보**일 뿐 영구 생성 금지, 좌표 미확인 시 생성 금지.");
        steps.Add("**unresolved endpoints에는 추론 선을 긋지 않음**.");
        steps.Add(viewportOk
            ? $"viewport extents ({minX.ToString("G6", CultureInfo.InvariantCulture)},{minY.ToString("G6", CultureInfo.InvariantCulture)})-({maxX.ToString("G6", CultureInfo.InvariantCulture)},{maxY.ToString("G6", CultureInfo.InvariantCulture)}) · render 계획 {renders.Count}건."
            : "viewport 미확정 — VIEW_FAILED/NO_MATCH.");

        string commitState = !viewportOk ? "REFUSED_VIEW"
            : req.Mode == ZpdMode.CREATE && renders.Count > 0 ? "NOT_APPLIED(render plan only)"
            : "READ_ONLY(navigation)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-349 Zoom_PipeDraw PROVENANCE]");
        prov.AppendLine("zoom_and_drawing_creation_separate=TRUE");
        prov.AppendLine("no_permanent_geometry_from_navigation_only=TRUE");
        prov.AppendLine("unresolved_endpoints_no_inferred_line=TRUE");
        prov.AppendLine("match_viewport_and_explicit_render_separated=TRUE");
        prov.AppendLine("source_drawing_unmodified=TRUE");
        prov.AppendLine("write_scope=EXPLICIT_RENDER_PLAN_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-HOST-001|H13-T03|H13-T08|H13-T09");

        var viewportReceipt = "[G-349 NAVIGATION RECEIPT]\n" +
            "extents=" + (viewportOk
                ? string.Join(",", new[] { minX, minY, maxX, maxY }.Select(v => v.ToString("G9", CultureInfo.InvariantCulture)))
                : "NONE") +
            "\ncad_object_count_delta=0" +
            "\nzoom_written=FALSE(read-only navigation)";

        var renderReceipt = "[G-349 RENDER RECEIPT]\nrequested=" + (req.Mode == ZpdMode.CREATE) +
            "\nrender_plans=" + renders.Count +
            "\ncad_objects_planned=" + renders.Count +
            "\nsource_drawing_object_count_unchanged=" + (delta == 0);

        var manifest = "[ZOOMPIPEDRAW MANIFEST]\nmode=" + req.Mode + "\nview_rev=" + req.ViewRevision +
            "\nrows=" + rows.Count + "\nmatched=" + matched +
            "\nmatches=" + string.Join(";", matches.Select(m => m.RowKey + ":" + m.Status)) +
            "\nrenders=" + string.Join(";", renders.Select(p => p.Lineage)) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.RowKey + ":" + l.Kind)) +
            "\ncad_object_delta=" + delta +
            "\ncommit_state=" + commitState;

        var receipt = "[G-349 Zoom_PipeDraw RECEIPT]\nmatches=" + matches.Count +
            "\nmatched=" + matched +
            "\nrender_plans=" + renders.Count +
            "\ncad_object_count_delta=" + delta +
            "\nsource_drawing_modified=FALSE" +
            "\nwrite_scope=EXPLICIT_RENDER_PLAN_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_ZOOM_PREVIOUS_VIEW_BY_RECEIPT";

        return new ZpdResult(steps, errors, matches, renders, losses, viewportOk,
            viewportOk ? minX : 0, viewportOk ? minY : 0, viewportOk ? maxX : 0, viewportOk ? maxY : 0,
            delta, true, true, true, viewportReceipt, renderReceipt,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static ZpdResult Refused(List<string> steps, List<string> errors, List<ZpdLoss> losses) =>
        new(steps, errors, new List<ZpdMatch>(), new List<ZpdRenderPlan>(), losses, false, 0, 0, 0, 0, 0,
            true, true, true, "result=REFUSED", "", "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}