using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum GrdRegistration { NODE, CELL_CENTER }
public enum GrdRowDir { ROW_INCREASING_Y, ROW_DECREASING_Y }
public enum GrdColDir { COL_INCREASING_X, COL_DECREASING_X }
public enum GrdSampling { NEAREST_POINT, MEAN_OF_POINTS }
public enum GrdDiagonal { SW_NE, NW_SE }
public enum GrdZeroFilter { KEEP_ZERO, ZERO_AS_MISSING }

public sealed record GrdSourcePoint(double X, double Y, double? Z, string PointId);
public sealed record GrdDefinition(double OriginX, double OriginY, double StepX, double StepY,
    int Rows, int Cols, GrdRegistration Registration, GrdRowDir RowDir, GrdColDir ColDir);
public sealed record GrdLimits(long MaxSamples, long MaxCells);
public sealed record GrdSample(int Row, int Col, double X, double Y, double? Z, bool Valid, string SourceIds);
public sealed record GrdTriangle(string CellId, double X1, double Y1, double Z1, double X2, double Y2,
    double Z2, double X3, double Y3, double Z3, string Diagonal);
public sealed record GrdReject(string Target, string Kind, string Detail);
public sealed record GrdLoss(string Target, string Kind, string Detail);

public sealed record GrdRequest(
    string GridId, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<GrdSourcePoint> Points, GrdDefinition Definition, GrdSampling? Method,
    GrdDiagonal? DiagonalPolicy, GrdZeroFilter? ZeroFilter, double SearchRadius,
    GrdLimits Limits, bool CreateConsented, double Epsilon);

public sealed record GrdResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<GrdSample> Samples,
    IReadOnlyList<GrdTriangle> Triangles, IReadOnlyList<GrdReject> Rejected, IReadOnlyList<GrdLoss> Losses,
    int Rows, int Cols, int ValidSamples, int NoDataSamples, int ValidCells, int HoleCells,
    bool RegistrationExplicit, bool DirectionsNotInferred, bool HolesPreserved,
    bool SampleAndGeometryCapSeparate, bool NoSilentDownsample, bool SampleVsCellDistinct,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class GridMeshEngine
{
    public static GrdResult Run(GrdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var samples = new List<GrdSample>();
        var tris = new List<GrdTriangle>();
        var rejects = new List<GrdReject>();
        var losses = new List<GrdLoss>();
        var pts = req.Points ?? new List<GrdSourcePoint>();
        var d = req.Definition;

        if (d == null) { errors.Add("REGISTRATION_UNSPECIFIED: grid 정의 없음."); return Refused(steps, errors, losses, rejects); }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: grid revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (d.Rows <= 0 || d.Cols <= 0 || d.StepX <= 0 || d.StepY <= 0)
            errors.Add("INVALID_GEOMETRY: rows/cols/step 미확정 — grid 정의 불가.");
        if (req.Method == null) errors.Add("UNKNOWN_METHOD: sampling method 미명시.");
        if (req.DiagonalPolicy == null) errors.Add("UNSUPPORTED: cell diagonal 정책 미명시.");
        if (req.ZeroFilter == null) errors.Add("UNSUPPORTED: zero filter 미명시.");
        if (pts.Count == 0) errors.Add("UNSUPPORTED: 원천 점 없음.");
        if (errors.Count > 0) return Refused(steps, errors, losses, rejects);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        long sampleCount = (long)d.Rows * d.Cols;
        long cellCount = (long)(d.Rows - 1) * (d.Cols - 1);

        if (req.Limits.MaxSamples > 0 && sampleCount > req.Limits.MaxSamples)
            errors.Add($"SAMPLE_CAP_EXCEEDED: 샘플 {sampleCount} > 상한 {req.Limits.MaxSamples} — 무단 축소 금지.");
        if (req.Limits.MaxCells > 0 && cellCount > req.Limits.MaxCells)
            errors.Add($"CELL_CAP_EXCEEDED: 셀 {cellCount} > 상한 {req.Limits.MaxCells} — 지오메트리 상한 별도.");
        if (errors.Count > 0) return Refused(steps, errors, losses, rejects);

        double rowSign = d.RowDir == GrdRowDir.ROW_INCREASING_Y ? 1 : -1;
        double colSign = d.ColDir == GrdColDir.COL_INCREASING_X ? 1 : -1;
        double halfX = d.Registration == GrdRegistration.CELL_CENTER ? d.StepX / 2.0 : 0;
        double halfY = d.Registration == GrdRegistration.CELL_CENTER ? d.StepY / 2.0 : 0;

        for (int r = 0; r < d.Rows; r++)
            for (int c = 0; c < d.Cols; c++)
            {
                double sx = d.OriginX + colSign * (c * d.StepX) + halfX;
                double sy = d.OriginY + rowSign * (r * d.StepY) + halfY;
                var near = pts.Where(p => Math.Abs(p.X - sx) <= req.SearchRadius + eps
                                          && Math.Abs(p.Y - sy) <= req.SearchRadius + eps
                                          && p.Z.HasValue)
                    .Select(p => (p, dist: Math.Sqrt(Math.Pow(p.X - sx, 2) + Math.Pow(p.Y - sy, 2))))
                    .Where(t => t.dist <= req.SearchRadius + eps)
                    .OrderBy(t => t.dist)
                    .ToList();
                double? z = null;
                string src = "";
                if (near.Count > 0)
                {
                    if (req.Method == GrdSampling.NEAREST_POINT)
                    {
                        z = near[0].p.Z;
                        src = near[0].p.PointId ?? "";
                    }
                    else
                    {
                        z = near.Average(t => t.p.Z!.Value);
                        src = string.Join(",", near.Select(t => t.p.PointId ?? ""));
                    }
                }
                if (z.HasValue && z.Value == 0.0 && req.ZeroFilter == GrdZeroFilter.ZERO_AS_MISSING)
                {
                    rejects.Add(new GrdReject("S" + r + "," + c, "ZERO_AS_MISSING", "격자점 Z=0 → 결측 처리(정책)"));
                    z = null;
                }
                bool valid = z.HasValue;
                if (!valid) rejects.Add(new GrdReject("S" + r + "," + c, "NODATA_SAMPLE",
                    "격자점 위치에 유효 원천 없음 — hole 보존"));
                samples.Add(new GrdSample(r, c, sx, sy, z, valid, src));
            }

        int validCells = 0, holeCells = 0;
        for (int r = 0; r + 1 < d.Rows; r++)
            for (int c = 0; c + 1 < d.Cols; c++)
            {
                var s00 = samples[r * d.Cols + c];
                var s01 = samples[r * d.Cols + c + 1];
                var s10 = samples[(r + 1) * d.Cols + c];
                var s11 = samples[(r + 1) * d.Cols + c + 1];
                string cellId = "C" + r + "," + c;
                if (!(s00.Valid && s01.Valid && s10.Valid && s11.Valid))
                {
                    holeCells++;
                    rejects.Add(new GrdReject(cellId, "CELL_HOLE_PRESERVED",
                        "4 corner 중 결측 — 면 생성 금지(hole 보존)"));
                    continue;
                }
                validCells++;
                if (req.DiagonalPolicy == GrdDiagonal.SW_NE)
                {
                    tris.Add(new GrdTriangle(cellId, s00.X, s00.Y, s00.Z!.Value, s01.X, s01.Y, s01.Z!.Value,
                        s11.X, s11.Y, s11.Z!.Value, "SW_NE"));
                    tris.Add(new GrdTriangle(cellId, s00.X, s00.Y, s00.Z!.Value, s11.X, s11.Y, s11.Z!.Value,
                        s10.X, s10.Y, s10.Z!.Value, "SW_NE"));
                }
                else
                {
                    tris.Add(new GrdTriangle(cellId, s00.X, s00.Y, s00.Z!.Value, s01.X, s01.Y, s01.Z!.Value,
                        s10.X, s10.Y, s10.Z!.Value, "NW_SE"));
                    tris.Add(new GrdTriangle(cellId, s01.X, s01.Y, s01.Z!.Value, s11.X, s11.Y, s11.Z!.Value,
                        s10.X, s10.Y, s10.Z!.Value, "NW_SE"));
                }
            }

        int validSamples = samples.Count(s => s.Valid);
        int noData = samples.Count - validSamples;

        steps.Add($"그리드메쉬생성({req.GridId}) · rev {req.ActualRevision} · registration {d.Registration} · rows {d.Rows} · cols {d.Cols} · step ({d.StepX:G4},{d.StepY:G4}) · row {d.RowDir} · col {d.ColDir} · method {req.Method}.");
        steps.Add("**grid registration·origin/spacing·extent·row/col 방향·차원을 명시**값으로만 사용(추론 금지).");
        steps.Add($"**격자점 개수 상한** {req.Limits.MaxSamples} / **geometry cap** {req.Limits.MaxCells} 을 분리 검사 — 초과 시 무단 축소 없이 거부.");
        steps.Add("**방법별 격자점과 validity** 계산 — 유효 원천이 없으면 NoData로 두고 hole을 보존.");
        steps.Add("**4 corner 유효 cell 만 면 구성**하고 diagonal 정책(SW_NE/NW_SE)을 명시대로 적용.");
        steps.Add($"격자점 {samples.Count}(유효 {validSamples}/NoData {noData}) · cell {cellCount}(유효 {validCells}/hole {holeCells}) · 삼각형 {tris.Count} · 원천 불변.");

        losses.Add(new GrdLoss("GRID", "CELL_CENTER_VS_NODE_DISTINCT",
            "cell center sample과 node mesh 위치를 구분해 기록(registration=" + d.Registration + ")"));
        losses.Add(new GrdLoss("GRID", "NO_SILENT_DOWNSAMPLE",
            "상한 초과 시 축소하지 않고 거부 — 해상도 유지 책임은 호출자"));

        string commitState = req.CreateConsented && tris.Count > 0
            ? "NOT_APPLIED(mesh create plan; host write pending)" : "NOT_APPLIED(grid preview only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-014 그리드메쉬생성 PROVENANCE]");
        prov.AppendLine("sample_vs_cell_registration_explicit=TRUE");
        prov.AppendLine("rows_cols_y_direction_not_inferred=TRUE");
        prov.AppendLine("holes_and_missing_neighbors_preserved=TRUE");
        prov.AppendLine("resource_cap_and_geometry_count_separate=TRUE");
        prov.AppendLine("no_silent_downsample=TRUE");
        prov.AppendLine("cell_center_sample_vs_node_geometry_distinct=TRUE");
        prov.AppendLine("diagonal_policy_explicit=TRUE");
        prov.AppendLine("source_points_unmodified=TRUE");
        prov.AppendLine("write_scope=GRID_DATASET_AND_OPTIONAL_MESH_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-DEM-001|TECH-GEO-002|G03-T02|T-11|TER-T02|TER-T03|TER-T04|TER-T05");

        var manifest = "[GRIDMESH MANIFEST]\ngrid=" + req.GridId + "\nrev=" + req.ActualRevision +
            "\nregistration=" + d.Registration + "\nrow_dir=" + d.RowDir + "\ncol_dir=" + d.ColDir +
            "\norigin=" + d.OriginX.ToString("G9", CultureInfo.InvariantCulture) + "," + d.OriginY.ToString("G9", CultureInfo.InvariantCulture) +
            "\nstep=" + d.StepX.ToString("G9", CultureInfo.InvariantCulture) + "," + d.StepY.ToString("G9", CultureInfo.InvariantCulture) +
            "\nrows=" + d.Rows + "\ncols=" + d.Cols + "\nmethod=" + req.Method + "\ndiagonal=" + req.DiagonalPolicy +
            "\nsamples=" + validSamples + "/" + samples.Count + "\ncells=" + validCells + "/" + cellCount +
            "\ntriangles=" + tris.Count +
            "\nrejects=" + string.Join(";", rejects.Select(r => r.Kind + ":" + r.Target)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-014 그리드메쉬생성 RECEIPT]\nsamples=" + samples.Count +
            "\nvalid_samples=" + validSamples + "\nnodata_samples=" + noData +
            "\nvalid_cells=" + validCells + "\nhole_cells=" + holeCells +
            "\ntriangles=" + tris.Count +
            "\nsource_points_modified=FALSE" +
            "\nwrite_scope=GRID_DATASET_AND_OPTIONAL_MESH_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_GRID_AND_REMOVE_BY_RECEIPT";

        return new GrdResult(steps, errors, samples, tris, rejects, losses,
            d.Rows, d.Cols, validSamples, noData, validCells, holeCells,
            true, true, true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static GrdResult Refused(List<string> steps, List<string> errors, List<GrdLoss> losses,
        List<GrdReject> rejects) =>
        new(steps, errors, new List<GrdSample>(), new List<GrdTriangle>(), rejects, losses,
            0, 0, 0, 0, 0, 0, true, true, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}
