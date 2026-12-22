using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TfeMode { QUERY, LABEL }
public enum TfeSampling { UNSPECIFIED, BARYCENTRIC }

public sealed record TfePoint(double X, double Y, double Z);
public sealed record TfeTriangle(string TriangleId, TfePoint A, TfePoint B, TfePoint C);
public sealed record TfeQuery(string QueryId, double X, double Y);
public sealed record TfeStyle(string Layer, double TextHeight, string BlockName);

public sealed record TfeSample(string QueryId, string Status, double? Z, IReadOnlyList<string> Contributors,
    IReadOnlyList<double> Weights, string Detail);
public sealed record TfeDiagnostic(string Target, string Kind, string Detail);

public sealed record TfeRequest(
    string ExpectedFileRevision, string FileRevision, string FilePath,
    TfeSampling Sampling, bool SamplingExplicit, double EdgeTolerance,
    IReadOnlyList<TfeTriangle> Triangles, IReadOnlyList<TfeQuery> Queries,
    TfeMode Mode, bool StyleExplicit, TfeStyle Style);

public sealed record TfeResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<TfeSample> Samples,
    IReadOnlyList<TfeDiagnostic> Diagnostics, bool NoExtrapolation, bool SharedEdgeSingleResultWithContributors,
    bool FileImmutable, bool SameContractForEquivalentDataset, int DisplayObjectsPlanned,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class TinFileElevationEngine
{
    public static TfeResult Run(TfeRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var samples = new List<TfeSample>();
        var diags = new List<TfeDiagnostic>();
        var tris = req.Triangles ?? new List<TfeTriangle>();
        var queries = req.Queries ?? new List<TfeQuery>();
        var style = req.Style ?? new TfeStyle("", 0, "");

        if (string.IsNullOrWhiteSpace(req.ExpectedFileRevision) || req.FileRevision != req.ExpectedFileRevision)
            errors.Add($"STALE_FILE: TIN 파일 revision '{req.FileRevision}' ≠ '{req.ExpectedFileRevision}' — 재parse 필요.");
        if (string.IsNullOrWhiteSpace(req.FilePath))
            errors.Add("UNSUPPORTED: TIN FileRef 미지정.");
        if (!req.SamplingExplicit || req.Sampling == TfeSampling.UNSPECIFIED)
            errors.Add("UNSUPPORTED: 샘플링 모드 미명시 — 기본 외삽/모드 추정 금지.");
        else if (req.Sampling != TfeSampling.BARYCENTRIC)
            errors.Add("UNSUPPORTED: 지원하지 않는 샘플링 모드 — unresolved 유지.");
        if (tris.Count == 0) errors.Add("UNSUPPORTED: TIN 면 없음.");
        if (queries.Count == 0) errors.Add("UNSUPPORTED: 조회 좌표 없음.");
        if (req.Mode == TfeMode.LABEL && (!req.StyleExplicit || style.TextHeight <= 0 || string.IsNullOrWhiteSpace(style.Layer)))
            errors.Add("UNSUPPORTED: 표기 스타일(레이어/문자높이) 미명시 — 기본값 채택 금지.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        double tol = req.EdgeTolerance > 0 ? req.EdgeTolerance : 1e-9;

        foreach (var t in tris)
        {
            double area2 = (t.B.X - t.A.X) * (t.C.Y - t.A.Y) - (t.C.X - t.A.X) * (t.B.Y - t.A.Y);
            if (Math.Abs(area2) <= tol)
                diags.Add(new TfeDiagnostic(t.TriangleId, "DEGENERATE_TRIANGLE", "면적 0 — 보간 대상에서 제외"));
        }

        foreach (var q in queries)
        {
            var hits = new List<(TfeTriangle Tri, double Wa, double Wb, double Wc)>();
            foreach (var t in tris)
            {
                double area2 = (t.B.X - t.A.X) * (t.C.Y - t.A.Y) - (t.C.X - t.A.X) * (t.B.Y - t.A.Y);
                if (Math.Abs(area2) <= tol) continue;
                double wb = ((q.X - t.A.X) * (t.C.Y - t.A.Y) - (t.C.X - t.A.X) * (q.Y - t.A.Y)) / area2;
                double wc = ((t.B.X - t.A.X) * (q.Y - t.A.Y) - (q.X - t.A.X) * (t.B.Y - t.A.Y)) / area2;
                double wa = 1 - wb - wc;
                if (wa >= -tol && wb >= -tol && wc >= -tol)
                    hits.Add((t, wa, wb, wc));
            }

            if (hits.Count == 0)
            {
                samples.Add(new TfeSample(q.QueryId, "OUTSIDE_TIN", null, new List<string>(), new List<double>(),
                    "TIN 외부 — **기본 외삽 금지**(미해결로 유지)"));
                diags.Add(new TfeDiagnostic(q.QueryId, "OUTSIDE_TIN", "조회점이 모든 면 밖 — 외삽하지 않음"));
                continue;
            }

            var zs = hits.Select(h => h.Wa * h.Tri.A.Z + h.Wb * h.Tri.B.Z + h.Wc * h.Tri.C.Z).ToList();
            bool consistent = zs.Max() - zs.Min() <= tol;
            if (!consistent)
            {
                samples.Add(new TfeSample(q.QueryId, "EDGE_INCONSISTENT", null,
                    hits.Select(h => h.Tri.TriangleId).ToList(), new List<double>(),
                    $"공유 엣지 후보 간 Z 차이 { (zs.Max() - zs.Min()).ToString("G6", CultureInfo.InvariantCulture) } > 공차 {tol.ToString("G6", CultureInfo.InvariantCulture)}"));
                diags.Add(new TfeDiagnostic(q.QueryId, "EDGE_INCONSISTENT", "공유 엣지 값이 공차 내 일치하지 않음"));
                continue;
            }

            var primary = hits[0];
            string status = hits.Count == 1 ? "INSIDE" : "SHARED_EDGE";
            samples.Add(new TfeSample(q.QueryId, status, Math.Round(zs[0], 9),
                hits.Select(h => h.Tri.TriangleId).ToList(),
                new List<double> { Math.Round(primary.Wa, 9), Math.Round(primary.Wb, 9), Math.Round(primary.Wc, 9) },
                hits.Count == 1 ? "barycentric 보간" : $"공유 엣지 — 단일 결과에 contributor {hits.Count}건 유지"));
        }

        int display = req.Mode == TfeMode.LABEL ? samples.Count(s => s.Status == "INSIDE" || s.Status == "SHARED_EDGE") : 0;

        steps.Add($"TinFileElev({req.Mode}) · 파일 '{req.FilePath}' rev {req.FileRevision} · 면 {tris.Count} · 조회 {queries.Count} · 샘플링 {req.Sampling} · 공차 {tol:G6}.");
        steps.Add("면 후보 인덱싱 후 **barycentric weights + Z 보간** · **외삽 금지**(TIN 외부는 OUTSIDE_TIN unresolved).");
        steps.Add("공유 엣지는 **단일 결과 + 모든 contributor 유지**하고 공차 내 일치해야 함(불일치 시 EDGE_INCONSISTENT).");
        steps.Add(req.Mode == TfeMode.LABEL
            ? $"표기 계획 {display}건(스타일 {style.Layer}/{style.TextHeight:G4}) · 원본 TIN 파일 불변."
            : "조회 전용 — 표기/도면 변경 없음 · 원본 TIN 파일 불변.");

        string commitState = req.Mode == TfeMode.QUERY ? "READ_ONLY(query)" : "NOT_APPLIED(label plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-012 TinFileElev PROVENANCE]");
        prov.AppendLine("no_default_extrapolation=TRUE");
        prov.AppendLine("shared_edge_single_result_with_contributors=TRUE");
        prov.AppendLine("edge_values_must_match_within_tolerance=TRUE");
        prov.AppendLine("file_and_cad_tin_share_same_query_contract=TRUE");
        prov.AppendLine("source_file_immutable=TRUE");
        prov.AppendLine("unsupported_modes_remain_unresolved=TRUE");
        prov.AppendLine("reuse=TECH-FILE-001|TECH-TIN-001|G03-T06|T-11|TER-T03");

        var manifest = "[TINFILEELEV MANIFEST]\nmode=" + req.Mode + "\nfile=" + req.FilePath +
            "\nfile_rev=" + req.FileRevision + "\nsampling=" + req.Sampling +
            "\ntriangles=" + tris.Count + "\nqueries=" + queries.Count +
            "\nstatuses=" + string.Join(";", samples.Select(s => s.QueryId + ":" + s.Status)) +
            "\ntolerance=" + tol.ToString("G6", CultureInfo.InvariantCulture) +
            "\ndiagnostics=" + diags.Count +
            "\ndisplay_planned=" + display;

        var receipt = "[G-012 TinFileElev RECEIPT]\nsamples=" + samples.Count +
            "\ndisplay_objects=" + display +
            "\nsource_file_modified=FALSE\ntin_geometry_modified=FALSE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_LABELS_BY_RECEIPT";

        return new TfeResult(steps, errors, samples, diags, true, true, true, true, display,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static TfeResult Refused(List<string> steps, List<string> errors, List<TfeDiagnostic> diags) =>
        new(steps, errors, new List<TfeSample>(), diags, true, true, true, true, 0,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}