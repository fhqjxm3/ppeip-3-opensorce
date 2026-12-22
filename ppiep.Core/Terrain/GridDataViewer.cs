using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum GrvMode { QUERY, MARK }
public enum GrvIndexPolicy { UNSPECIFIED, CELL_HALF_OPEN, NEAREST_NODE }
public enum GrvRowOrder { UNSPECIFIED, ROW0_AT_NORTH }

public sealed record GrvFormat(string ProfileName, string Encoding, string Locale, GrvRowOrder RowOrder);
public sealed record GrvHeader(int DeclaredWidth, int DeclaredHeight);
public sealed record GrvRegistration(double OriginX, double OriginY, double StepX, double StepY);
public sealed record GrvQuery(string QueryId, double X, double Y);
public sealed record GrvMarkerStyle(string Layer, double Size, string BlockName);

public sealed record GrvCellReport(string QueryId, string Status, int? Row, int? Column,
    double? RawValue, bool IsNoData, double CellCenterX, double CellCenterY,
    double WorldX, double WorldY, string Detail);
public sealed record GrvDiagnostic(string Target, string Kind, string Detail);

public sealed record GrvRequest(
    string ExpectedFileRevision, string FileRevision, string FilePath,
    bool FormatExplicit, GrvFormat Format, GrvHeader Header, IReadOnlyList<IReadOnlyList<double>> Rows,
    GrvRegistration Registration, bool NoDataExplicit, double NoDataValue,
    GrvIndexPolicy IndexPolicy, bool IndexPolicyExplicit,
    IReadOnlyList<GrvQuery> Queries, GrvMode Mode, bool StyleExplicit, GrvMarkerStyle Style);

public sealed record GrvResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<GrvCellReport> Reports,
    IReadOnlyList<GrvDiagnostic> Diagnostics, bool DimensionsMatched, bool BorderPolicyNamed,
    bool CellGeometrySeparateFromSampleCenter, bool NearestNodeSeparate, bool SourceGridImmutable,
    int MarkersPlanned, string CommitState, string Manifest, string Provenance, string Receipt);

public static class GridDataViewerEngine
{
    public static GrvResult Run(GrvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var reports = new List<GrvCellReport>();
        var diags = new List<GrvDiagnostic>();
        var rows = req.Rows ?? new List<IReadOnlyList<double>>();
        var queries = req.Queries ?? new List<GrvQuery>();
        var fmt = req.Format ?? new GrvFormat("", "", "", GrvRowOrder.UNSPECIFIED);
        var reg = req.Registration ?? new GrvRegistration(0, 0, 0, 0);
        var style = req.Style ?? new GrvMarkerStyle("", 0, "");

        if (string.IsNullOrWhiteSpace(req.ExpectedFileRevision) || req.FileRevision != req.ExpectedFileRevision)
            errors.Add($"STALE_FILE: GRID 파일 revision '{req.FileRevision}' ≠ '{req.ExpectedFileRevision}' — 재parse 필요.");
        if (string.IsNullOrWhiteSpace(req.FilePath)) errors.Add("UNSUPPORTED: GRID FileRef 미지정.");
        if (!req.FormatExplicit || string.IsNullOrWhiteSpace(fmt.ProfileName))
            errors.Add("UNSUPPORTED: GRID format profile 미명시 — encoding/locale 추정 금지.");
        else if (fmt.RowOrder == GrvRowOrder.UNSPECIFIED)
            errors.Add("UNSUPPORTED: row traversal(행 순서) 미명시 — header semantics 재해석 금지.");
        if (req.Header == null) errors.Add("UNSUPPORTED: header 없음.");
        if (!req.IndexPolicyExplicit || req.IndexPolicy == GrvIndexPolicy.UNSPECIFIED)
            errors.Add("UNSUPPORTED: 조회 index 정책 미명시 — 경계점 처리를 임의 결정하지 않음.");

        int actualRows = rows.Count;
        int actualCols = actualRows > 0 ? rows[0].Count : 0;
        if (req.Header != null)
        {
            if (req.Header.DeclaredWidth <= 0 || req.Header.DeclaredHeight <= 0)
                errors.Add($"AMBIGUOUS_HEADER: 선언 dimension {req.Header.DeclaredWidth}x{req.Header.DeclaredHeight} — 재해석 금지.");
            else if (req.Header.DeclaredWidth != actualCols || req.Header.DeclaredHeight != actualRows)
                errors.Add($"DIMENSION_MISMATCH: header {req.Header.DeclaredWidth}x{req.Header.DeclaredHeight} ≠ 실제 {actualCols}x{actualRows} — 재해석 금지.");
        }
        if (!req.NoDataExplicit) errors.Add("UNSUPPORTED: NoData 값 미명시 — 결측 판정 기준 필요.");
        if (reg.StepX == 0 || reg.StepY == 0) errors.Add("UNSUPPORTED: step(격자 간격) 0 — affine 역변환 불가.");
        if (queries.Count == 0) errors.Add("UNSUPPORTED: 조회 좌표 없음.");
        if (req.Mode == GrvMode.MARK && (!req.StyleExplicit || style.Size <= 0 || string.IsNullOrWhiteSpace(style.Layer)))
            errors.Add("UNSUPPORTED: marker 스타일(레이어/크기) 미명시 — 기본값 채택 금지.");

        bool dimsMatched = req.Header != null && req.Header.DeclaredWidth == actualCols && req.Header.DeclaredHeight == actualRows;
        if (errors.Count > 0) return Refused(steps, errors, diags, dimsMatched);

        int w = actualCols, h = actualRows;

        foreach (var q in queries)
        {
            double fx = (q.X - reg.OriginX) / reg.StepX;
            double fy = (q.Y - reg.OriginY) / reg.StepY;

            if (req.IndexPolicy == GrvIndexPolicy.NEAREST_NODE)
            {
                int nx = (int)Math.Round(fx, MidpointRounding.AwayFromZero);
                int ny = (int)Math.Round(fy, MidpointRounding.AwayFromZero);
                if (nx < 0 || nx >= w || ny < 0 || ny >= h)
                {
                    reports.Add(new GrvCellReport(q.QueryId, "OUTSIDE_GRID", null, null, null, false, 0, 0, q.X, q.Y,
                        "격자 노드 범위 밖 — 외삽 금지"));
                    diags.Add(new GrvDiagnostic(q.QueryId, "OUTSIDE_GRID", "nearest node가 범위 밖"));
                    continue;
                }
                int nrow = h - 1 - ny;
                double nv = rows[nrow][nx];
                reports.Add(new GrvCellReport(q.QueryId, nv == req.NoDataValue ? "NODATA" : "NEAREST_NODE", nrow, nx,
                    nv == req.NoDataValue ? (double?)null : nv, nv == req.NoDataValue, q.X, q.Y, q.X, q.Y,
                    "nearest node는 cell 조회와 별도 계약"));
                continue;
            }

            int col = (int)Math.Floor(fx);
            int iy = (int)Math.Floor(fy);
            if (col < 0 || col >= w || iy < 0 || iy >= h)
            {
                reports.Add(new GrvCellReport(q.QueryId, "OUTSIDE_GRID", null, null, null, false, 0, 0, q.X, q.Y,
                    "격자 범위 밖 — 외삽 금지"));
                diags.Add(new GrvDiagnostic(q.QueryId, "OUTSIDE_GRID", "반개구간 인덱스가 범위 밖"));
                continue;
            }
            int row = h - 1 - iy;
            double v = rows[row][col];
            double cx = reg.OriginX + (col + 0.5) * reg.StepX;
            double cy = reg.OriginY + (iy + 0.5) * reg.StepY;
            bool noData = v == req.NoDataValue;
            reports.Add(new GrvCellReport(q.QueryId, noData ? "NODATA" : "CELL", row, col,
                noData ? (double?)null : v, noData, cx, cy, q.X, q.Y,
                noData ? "NoData 셀 — 값 없음(0으로 대체 금지)" : "반개구간 cell lookup"));
        }

        int markers = req.Mode == GrvMode.MARK
            ? reports.Count(r => r.Status == "CELL" || r.Status == "NEAREST_NODE") : 0;

        steps.Add($"그리드데이터보기({req.Mode}) · 파일 '{req.FilePath}' rev {req.FileRevision} · profile '{fmt.ProfileName}'({fmt.Encoding}/{fmt.Locale}) · {w}×{h} · 정책 {req.IndexPolicy}.");
        var hdr = req.Header ?? new GrvHeader(-1, -1);
        steps.Add($"header {hdr.DeclaredWidth}x{hdr.DeclaredHeight} = 실제 {w}x{h} **일치** — 불일치·모호 header는 재해석하지 않음.");
        steps.Add("registration/affine **역변환** 후 반개구간 [0,width)×[0,height) 셀 조회 · 경계점은 명명 정책(상위 셀) 귀속 · **nearest node는 별도 계약**.");
        steps.Add("**격자 셀 기하 중심과 표고점 중심을 구분**해 보고 · 원본 grid 텍스트 불변.");
        steps.Add(req.Mode == GrvMode.MARK
            ? $"선택 marker 계획 {markers}건(스타일 {style.Layer}/{style.Size:G4}) — 원본 grid 불변."
            : "조회 전용 — marker/도면 변경 없음.");

        string commitState = req.Mode == GrvMode.QUERY ? "READ_ONLY(query)" : "NOT_APPLIED(marker plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-015 그리드데이터보기 PROVENANCE]");
        prov.AppendLine("read_default_no_mutation=TRUE");
        prov.AppendLine("header_semantics_and_nodata_explicit=TRUE");
        prov.AppendLine("invalid_dimensions_or_ambiguous_header_not_reinterpreted=TRUE");
        prov.AppendLine("border_point_follows_named_index_policy=TRUE");
        prov.AppendLine("cell_geometry_distinct_from_sample_center=TRUE");
        prov.AppendLine("nearest_node_separate_from_cell_lookup=TRUE");
        prov.AppendLine("half_open_cell_range=[0,width)x[0,height)");
        prov.AppendLine("source_grid_immutable=TRUE");
        prov.AppendLine("reuse=TECH-DEM-001|TECH-FILE-001|T-11|TER-T04|TER-T05");

        var manifest = "[GRIDDATAVIEW MANIFEST]\nmode=" + req.Mode + "\nfile=" + req.FilePath +
            "\nfile_rev=" + req.FileRevision + "\nprofile=" + fmt.ProfileName +
            "\nencoding=" + fmt.Encoding + "\nlocale=" + fmt.Locale + "\nrow_order=" + fmt.RowOrder +
            "\ndimensions=" + w + "x" + h +            "\ndeclared=" + hdr.DeclaredWidth + "x" + hdr.DeclaredHeight +
            "\ndimensions_matched=" + dimsMatched +
            "\norigin=(" + reg.OriginX.ToString("G6", CultureInfo.InvariantCulture) + "," + reg.OriginY.ToString("G6", CultureInfo.InvariantCulture) + ")" +
            "\nstep=(" + reg.StepX.ToString("G6", CultureInfo.InvariantCulture) + "," + reg.StepY.ToString("G6", CultureInfo.InvariantCulture) + ")" +
            "\nindex_policy=" + req.IndexPolicy + "\nnodata=" + req.NoDataValue.ToString("G6", CultureInfo.InvariantCulture) +
            "\nresults=" + string.Join(";", reports.Select(r => r.QueryId + ":" + r.Status +
                (r.Row.HasValue ? $"[{r.Row},{r.Column}]" : ""))) +
            "\ndiagnostics=" + diags.Count + "\nmarkers_planned=" + markers;

        var receipt = "[G-015 그리드데이터보기 RECEIPT]\nreports=" + reports.Count +
            "\nmarkers=" + markers +
            "\nsource_grid_modified=FALSE\nfile_written=FALSE" +
            "\nwrite_scope=SELECTED_MARKERS_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_MARKERS_BY_RECEIPT";

        return new GrvResult(steps, errors, reports, diags, dimsMatched, true, true, true, true,
            markers, commitState, manifest, prov.ToString(), receipt);
    }

    private static GrvResult Refused(List<string> steps, List<string> errors, List<GrvDiagnostic> diags, bool dimsMatched) =>
        new(steps, errors, new List<GrvCellReport>(), diags, dimsMatched, true, true, true, true, 0,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}
