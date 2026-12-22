using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum XscMode { CREATE, PUBLISH }
public enum XscIntegration { UNSPECIFIED, AVERAGE_END_AREA, PRISMOID }

public sealed record XscStation(string StationId, double Offset, double? Eg, double? Fg);
public sealed record XscMaterialInterval(string MaterialCode, double From, double To);
public sealed record XscExportResult(bool Requested, bool Written, string Detail);

public sealed record XscSectionArea(string StationId, double? CutDepth, double? ExcavationArea,
    double? PipeArea, string Status, string Detail);
public sealed record XscVolumeInterval(string FromStation, string ToStation, double Length, string Method,
    double? Volume, string Status);
public sealed record XscLoss(string Target, string Kind, string Detail);

public sealed record XscRequest(
    XscMode Mode, string RouteOccurrence, string SectionOccurrence,
    string ExpectedRevision, string ActualRevision, bool SectionSnapshotPresent,
    bool DatumUnitExplicit, string Unit, string Datum,
    IReadOnlyList<XscStation> Stations,
    string PipeNominalId, bool CatalogKnown, double? ActualOd, string Material,
    bool ExcavationParamsExplicit, double ExcavationWidth,
    bool PavementParamsExplicit, double? PavementThickness,
    IReadOnlyList<XscMaterialInterval> MaterialIntervals,
    XscIntegration Integration, bool IntegrationExplicit,
    bool ScaleProfileExplicit, string ScaleProfile,
    bool SkewResolved, double SkewDeg, bool CurveCorrectionResolved,
    bool ExportRequested, bool ExportParamsExplicit,
    bool Publishing, bool ExportWillFail, bool PublishConsented, bool CreateConsented);

public sealed record XscResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<XscSectionArea> Areas, IReadOnlyList<XscVolumeInterval> Volumes,
    IReadOnlyList<XscLoss> Losses, IReadOnlyList<string> IncompleteIntervals,
    bool Partial, string OverallStatus,
    bool CutFillSeparateFromVolume, bool UnitVolumeBasisUnresolved, bool SourceImmutable,
    bool CadCommitSeparateFromFileCommit, string CadCommit, string FileCommit,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class PipeCrossSectionEngine
{
    public static XscResult Run(XscRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var areas = new List<XscSectionArea>();
        var volumes = new List<XscVolumeInterval>();
        var losses = new List<XscLoss>();
        var incomplete = new List<string>();
        var stations = (req.Stations ?? new List<XscStation>()).OrderBy(s => s.Offset).ToList();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: 종횡단 snapshot revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (!req.SectionSnapshotPresent || stations.Count == 0)
            errors.Add("MISSING_SECTION: 동일 route/section occurrence의 종횡단 snapshot 없음.");
        if (!req.DatumUnitExplicit || string.IsNullOrWhiteSpace(req.Unit) || string.IsNullOrWhiteSpace(req.Datum))
            errors.Add("UNKNOWN_DATUM: unit/datum 미명시 — 표고·물량 기준 확정 불가.");
        if (!req.CatalogKnown)
            losses.Add(new XscLoss("PIPE:" + req.PipeNominalId, "UNKNOWN_CATALOG",
                "관 규격 카탈로그 미확인 — 공칭 치수 기반 geometry 생성 금지(실치수만 사용)"));
        if (!req.ActualOd.HasValue && !req.CatalogKnown)
            errors.Add("UNKNOWN_CATALOG: 실치수도 카탈로그도 없어 관 geometry 확정 불가.");
        var overlaps = DetectOverlaps(req.MaterialIntervals ?? new List<XscMaterialInterval>());
        if (overlaps.Count > 0)
            errors.Add($"OVERLAP_MATERIAL: 재료 구간 중복 [{string.Join(",", overlaps)}] — 임의 분할 금지.");
        if (!req.ExcavationParamsExplicit)
            errors.Add("UNSUPPORTED: 굴착(폭/깊이) 파라미터 미명시 — 단면 후보 생성 금지.");
        if (!req.PavementParamsExplicit)
            errors.Add("UNSUPPORTED: 포장(두께) 파라미터 미명시 — 단면 후보 생성 금지.");
        else if (!req.PavementThickness.HasValue || req.PavementThickness.Value < 0)
            errors.Add("PAVEMENT_THICKNESS_REQUIRED: 포장 두께(0 이상) 명시 필수 — 0은 유효(포장 없음).");
        if (!req.IntegrationExplicit || req.Integration == XscIntegration.UNSPECIFIED)
            errors.Add("UNSUPPORTED: 구간 적분법 미명시 — 절성토와 물량 적분은 별도 항목.");
        if (!req.ScaleProfileExplicit || string.IsNullOrWhiteSpace(req.ScaleProfile))
            errors.Add("UNSUPPORTED: 축척/수량 프로필 미명시.");
        if (req.ExportRequested && !req.ExportParamsExplicit)
            errors.Add("UNSUPPORTED: export 파라미터 미명시.");
        if (req.Mode == XscMode.PUBLISH && req.Publishing && !req.PublishConsented)
            errors.Add("PUBLISH_CONSENT_REQUIRED: 발행(export)은 명시 동의 필요.");
        if (!req.CreateConsented)
            errors.Add("CREATE_CONSENT_REQUIRED: 횡단단면 생성은 명시 동의 필요.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        foreach (var st in stations)
        {
            if (st == null) continue;
            if (!st.Eg.HasValue || !st.Fg.HasValue)
            {
                areas.Add(new XscSectionArea(st.StationId ?? "", null, null, null, "UNKNOWN_VALUE",
                    "EG/FG 결측 — 0으로 대체하지 않음"));
                losses.Add(new XscLoss("STATION:" + st.StationId, "UNKNOWN_VALUE", "EG/FG 결측"));
                continue;
            }
            double depth = st.Eg.Value - st.Fg.Value;
            if (depth < 0)
                losses.Add(new XscLoss("STATION:" + st.StationId, "EXPOSED_PIPE_OR_FILL_REQUIRED",
                    $"EG < FG (depth={depth.ToString("G6", CultureInfo.InvariantCulture)}) — 관 노출 또는 성토 필요"));
            double pave = req.PavementThickness.GetValueOrDefault(0);
            double excDepth = Math.Max(0, depth - pave);
            double? exc = req.ExcavationParamsExplicit ? req.ExcavationWidth * excDepth : (double?)null;
            double? pipeArea = req.ActualOd.HasValue
                ? Math.PI * Math.Pow(req.ActualOd.Value / 2.0, 2) : (double?)null;
            areas.Add(new XscSectionArea(st.StationId ?? "", Math.Round(depth, 9),
                exc.HasValue ? Math.Round(exc.Value, 9) : (double?)null,
                pipeArea.HasValue ? Math.Round(pipeArea.Value, 9) : (double?)null,
                "COMPUTED", $"cut/fill={depth.ToString("G9", CultureInfo.InvariantCulture)} · pavement={pave.ToString("G9", CultureInfo.InvariantCulture)} · excavation_depth={excDepth.ToString("G9", CultureInfo.InvariantCulture)} · area_model=EXPLICIT_RECTANGULAR"));
        }

        for (int i = 0; i < stations.Count - 1; i++)
        {
            var a = stations[i]; var b = stations[i + 1];
            if (a == null || b == null) continue;
            string pair = (a.StationId ?? "") + "~" + (b.StationId ?? "");
            var aa = areas.FirstOrDefault(x => x.StationId == a.StationId && x.Status == "COMPUTED");
            var ab = areas.FirstOrDefault(x => x.StationId == b.StationId && x.Status == "COMPUTED");
            double len = b.Offset - a.Offset;
            if (aa == null || ab == null || !aa.ExcavationArea.HasValue || !ab.ExcavationArea.HasValue)
            {
                incomplete.Add(pair);
                volumes.Add(new XscVolumeInterval(a.StationId ?? "", b.StationId ?? "", Math.Round(len, 9),
                    req.Integration.ToString(), null, "INCOMPLETE"));
                continue;
            }
            double a1 = aa.ExcavationArea.Value, a2 = ab.ExcavationArea.Value;
            double vol = req.Integration == XscIntegration.AVERAGE_END_AREA
                ? (a1 + a2) / 2.0 * len
                : (a1 + Math.Sqrt(Math.Max(0.0, a1 * a2)) + a2) / 3.0 * len;
            volumes.Add(new XscVolumeInterval(a.StationId ?? "", b.StationId ?? "", Math.Round(len, 9),
                req.Integration.ToString(), Math.Round(vol, 9), "COMPUTED"));
        }

        bool partial = !req.SkewResolved || !req.CurveCorrectionResolved;
        if (!req.SkewResolved)
            losses.Add(new XscLoss("FRAME", "SKEW_UNRESOLVED", $"skew {req.SkewDeg.ToString("G6", CultureInfo.InvariantCulture)}° 미보정 — PARTIAL"));
        if (!req.CurveCorrectionResolved)
            losses.Add(new XscLoss("FRAME", "CURVE_CORRECTION_UNRESOLVED", "곡선 보정 미정 — PARTIAL"));

        string cadCommit = req.Mode == XscMode.CREATE || req.Mode == XscMode.PUBLISH
            ? "NOT_APPLIED(cad section plan only)" : "NONE";
        string fileCommit = !req.ExportRequested ? "NOT_REQUESTED"
            : req.Mode != XscMode.PUBLISH ? "DEFERRED(publish only)"
            : req.ExportWillFail ? "FAILED" : "WRITTEN";
        bool exportFail = req.ExportRequested && req.Mode == XscMode.PUBLISH && req.ExportWillFail;
        if (exportFail)
            losses.Add(new XscLoss("EXPORT", "PARTIAL_COMMIT_EXPORT_FAILED",
                "CAD 단면 성공과 별개로 export 실패 — 전체 성공 보고 금지"));

        string overall = exportFail ? "PARTIAL_EXPORT_FAILED"
            : partial ? "PARTIAL"
            : (req.Mode == XscMode.PUBLISH ? "SUCCESS_PLANNED" : "PLANNED");
        string commitState = (req.Mode == XscMode.PUBLISH ? "PUBLISH_" : "CREATE_") + overall;

        steps.Add($"관로횡단({req.Mode}) · route/section '{req.RouteOccurrence}'/'{req.SectionOccurrence}' rev {req.ActualRevision} · station {stations.Count} · 적분 {req.Integration} · 축척 {req.ScaleProfile}.");
        steps.Add("**section frame 확정 → 관/굴착/기초/포장 geometry 후보 검증** 순서로 단면을 구성(면적 모델은 명시적 사각형 가정).");
        steps.Add("**EG/FG overlay와 material partition** 을 분리 계산하고 재료 구간 중복은 OVERLAP_MATERIAL로 거절.");
        steps.Add("**절성토(단면 값)와 구간 적분(물량)을 별도** 계산 — 결측 구간은 미완 구간으로 보고하고 0 대체 없음.");
        steps.Add($"CAD 커밋 `{cadCommit}` · 파일 커밋 `{fileCommit}` **별도** · 물량 기준은 **미확정(UNRESOLVED)** 유지.");
        steps.Add($"skew/곡선 보정 {(partial ? "미정 → PARTIAL" : "확정")} · 미완 구간 {incomplete.Count}건 · 손실 {losses.Count}건.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-095 관로횡단 PROVENANCE]");
        prov.AppendLine("source_preserved=TRUE");
        prov.AppendLine("output_and_commit_status_separate=TRUE");
        prov.AppendLine("provenance_retained=TRUE");
        prov.AppendLine("cut_fill_separate_from_interval_volume=TRUE");
        prov.AppendLine("quantity_basis=UNRESOLVED");
        prov.AppendLine("cad_commit_separate_from_file_commit=TRUE");
        prov.AppendLine("area_model=EXPLICIT_RECTANGULAR");
        prov.AppendLine("skew_curve_unknowns=UNRESOLVED");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-095.md)");
        prov.AppendLine("write_scope=SECTION_DRAWING_TABLE_AND_SPECIFIED_EXPORT_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-CATALOG-001|TECH-DATA-002|TECH-HOST-001|TECH-PROFILE-008|TECH-PROFILE-010|TECH-QTY-001|TECH-QTY-002|TECH-SECTION-VIEW-001|P11-T04|S12-T01..T07");

        var manifest = "[PIPECROSSSECTION MANIFEST]\nmode=" + req.Mode +
            "\nroute=" + req.RouteOccurrence + "\nsection=" + req.SectionOccurrence +
            "\nrev=" + req.ActualRevision + "\nunit=" + req.Unit + "\ndatum=" + req.Datum +
            "\npipe=" + req.PipeNominalId + "/od=" + (req.ActualOd.HasValue ? req.ActualOd.Value.ToString("G6", CultureInfo.InvariantCulture) : "UNKNOWN") +
            "/catalog=" + req.CatalogKnown +
            "\nexcavation_width=" + req.ExcavationWidth.ToString("G6", CultureInfo.InvariantCulture) +
            "\nintegration=" + req.Integration + "\nscale_profile=" + req.ScaleProfile +
            "\nareas=" + string.Join(";", areas.Select(a => a.StationId + ":" + a.Status + "/A=" + (a.ExcavationArea.HasValue ? a.ExcavationArea.Value.ToString("G6", CultureInfo.InvariantCulture) : "UNKNOWN"))) +
            "\nvolumes=" + string.Join(";", volumes.Select(v => v.FromStation + "~" + v.ToStation + "=" + (v.Volume.HasValue ? v.Volume.Value.ToString("G9", CultureInfo.InvariantCulture) : "INCOMPLETE"))) +
            "\nincomplete=" + string.Join(",", incomplete) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\noverall=" + overall + "\ncad_commit=" + cadCommit + "\nfile_commit=" + fileCommit +
            "\ncommit_state=" + commitState;

        var receipt = "[G-095 관로횡단 RECEIPT]\nareas=" + areas.Count +
            "\nvolumes=" + volumes.Count +
            "\nincomplete_intervals=" + incomplete.Count +
            "\ncad_commit=" + cadCommit + "\nfile_commit=" + fileCommit +
            "\nsource_modified=FALSE" +
            "\nquantity_basis=UNRESOLVED" +
            "\nwrite_scope=SECTION_DRAWING_TABLE_AND_SPECIFIED_EXPORT_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_BY_RECEIPT; failed_export_separate_from_cad_success";

        return new XscResult(steps, errors, areas, volumes, losses, incomplete, partial, overall,
            true, true, true, true, cadCommit, fileCommit, commitState, manifest, prov.ToString(), receipt);
    }

    private static List<string> DetectOverlaps(IReadOnlyList<XscMaterialInterval> intervals)
    {
        var res = new List<string>();
        var list = intervals.Where(x => x != null).OrderBy(x => x.From).ToList();
        for (int i = 0; i < list.Count - 1; i++)
            if (list[i + 1].From < list[i].To)
                res.Add(list[i].MaterialCode + "/" + list[i + 1].MaterialCode);
        return res;
    }

    private static XscResult Refused(List<string> steps, List<string> errors, List<XscLoss> losses) =>
        new(steps, errors, new List<XscSectionArea>(), new List<XscVolumeInterval>(), losses,
            new List<string>(), true, "REFUSED", true, true, true, true,
            "NONE", "NONE", "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}