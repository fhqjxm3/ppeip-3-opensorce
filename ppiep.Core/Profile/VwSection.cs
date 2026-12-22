using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum VwZSource { ExplicitTable, VWorld3D }
public enum VwEndpointPolicy { IncludeEnd, StopBeforeEnd }

public sealed record VwRouteAnchor(double Station, double X, double Y);
public sealed record VwZSample(double Station, double? RawZ, string Datum, string HeightKind, string ZUnit);
public sealed record VwProfilePoint(string Id, double Station, double X, double Y, double? Z, string State);
public sealed record VwSectionPoint(string Id, double Station, string Side, double Offset, double X, double Y);
public sealed record VwFilePlan(string FileName, string Kind, string Content, string CompletionState);

public sealed record VwExtractRequest(
    string Revision,
    IReadOnlyList<VwRouteAnchor> Anchors,
    double Interval,
    VwEndpointPolicy Endpoint,
    IReadOnlyList<VwZSample> Samples,
    VwZSource Source,
    string ProviderMeta,
    IReadOnlyList<double> SectionStations,
    double LeftWidth,
    double RightWidth,
    string OutputDir,
    string FileStem,
    double DisplayHScale,
    double DisplayVScale,
    bool ViewerRequested);

public sealed record VwSectionResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<VwProfilePoint> Profile,
    IReadOnlyList<VwSectionPoint> Sections,
    IReadOnlyList<VwFilePlan> Files,
    string Manifest,
    string Receipt);

public static class VwSectionEngine
{
    private static string F(double d) => d.ToString("R", CultureInfo.InvariantCulture);
    private static bool Finite(double d) => !double.IsNaN(d) && !double.IsInfinity(d);
    private const double Tol = 1e-9;

    public static VwSectionResult Run(VwExtractRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("REVISION_REQUIRED: 노선 revision 명시 필수.");
        if (req.Anchors == null || req.Anchors.Count < 2) errors.Add("ANCHORS_REQUIRED: 노선 앵커 2개 이상(물리 누가거리).");
        else
        {
            for (int i = 1; i < req.Anchors.Count; i++)
                if (req.Anchors[i].Station <= req.Anchors[i - 1].Station + Tol)
                { errors.Add("DUPLICATE_DISTANCE: 물리 측점 엄격 증가 필수(동일/역순 거리 거절)."); break; }
            if (req.Anchors.Any(a => !Finite(a.Station) || !Finite(a.X) || !Finite(a.Y)))
                errors.Add("NONFINITE: 앵커 좌표/측점 유한값 필수.");
        }
        if (req.Interval <= 0 || !Finite(req.Interval)) errors.Add("INTERVAL_INVALID: 표본 간격 양수 명시.");
        if (req.LeftWidth < 0 || req.RightWidth < 0 || !Finite(req.LeftWidth) || !Finite(req.RightWidth))
            errors.Add("WIDTH_INVALID: 횡단 좌/우 폭 0 이상 명시(음수 거절).");
        if (string.IsNullOrWhiteSpace(req.OutputDir) || string.IsNullOrWhiteSpace(req.FileStem))
            errors.Add("PATH_REQUIRED: 출력 경로/파일명 명시 필수(미저장 DWG 자동 경로 금지).");
        if (req.Source == VwZSource.VWorld3D && (req.ProviderMeta == null || !req.ProviderMeta.Contains("PROVIDER_VERIFIED")))
            errors.Add("PROVIDER_UNAVAILABLE: vWorld3D 실 프로바이더 검증 토큰 부재 — 정직 거절(ExplicitTable 대안).");
        if (req.Samples != null && req.Samples.Count > 0)
        {
            if (req.Samples.Any(s => string.IsNullOrWhiteSpace(s.Datum) || string.IsNullOrWhiteSpace(s.ZUnit)))
                errors.Add("DATUM_REQUIRED: 샘플별 기준면/단위 명시 필수.");
            var datums = req.Samples.Select(s => s.Datum + "|" + s.HeightKind + "|" + s.ZUnit).Distinct().ToList();
            if (datums.Count > 1) errors.Add("DATUM_MIXED: 서로 다른 기준면/높이종류/단위 혼합 금지(계약 TECH-VERTICAL-001).");
            if (req.Anchors != null && req.Anchors.Count >= 2)
            {
                double lo = req.Anchors[0].Station, hi = req.Anchors[req.Anchors.Count - 1].Station;
                if (req.Samples.Any(s => s.Station < lo - Tol || s.Station > hi + Tol))
                    errors.Add("OUTSIDE_RANGE: 표본 측점 노선 범위 밖(외삽 금지).");
            }
        }
        if (req.SectionStations != null && req.Anchors != null && req.Anchors.Count >= 2)
        {
            double lo = req.Anchors[0].Station, hi = req.Anchors[req.Anchors.Count - 1].Station;
            if (req.SectionStations.Any(s => s < lo - Tol || s > hi + Tol))
                errors.Add("OUTSIDE_RANGE: 횡단 측점 노선 범위 밖.");
        }
        if (errors.Count > 0) return Empty(steps, errors);

        var anchors = req.Anchors!;
        var samples = req.Samples ?? Array.Empty<VwZSample>();
        var secStations = req.SectionStations ?? Array.Empty<double>();
        double start = anchors[0].Station, end = anchors[anchors.Count - 1].Station;
        bool rawOnly = samples.Any(s => s.HeightKind == "UNKNOWN");
        steps.Add($"구간 [{F(start)},{F(end)}] · 간격 {F(req.Interval)} · endpoint={req.Endpoint} · 원천={req.Source}{(rawOnly ? " · RAW_ONLY(미확인 기준면 — derived 금지)" : "")}.");

        var grid = new List<double>();
        for (double s = start; s < end - Tol; s += req.Interval) grid.Add(s);
        if (req.Endpoint == VwEndpointPolicy.IncludeEnd && (grid.Count == 0 || Math.Abs(grid[grid.Count - 1] - end) > Tol))
            grid.Add(end);
        steps.Add($"표본 그리드 {grid.Count}점(endpoint 정책 적용·중복 거리 제거).");

        var profile = new List<VwProfilePoint>();
        var segments = new List<string>();
        int segStart = -1;
        for (int i = 0; i < grid.Count; i++)
        {
            double s = grid[i];
            var (x, y) = InterpolateXY(anchors, s);
            var match = samples.FirstOrDefault(z => Math.Abs(z.Station - s) <= Tol);
            double? zv = match?.RawZ;
            string state = zv.HasValue ? "OK" : "GAP";
            profile.Add(new VwProfilePoint($"{req.FileStem}-p{i:D4}", s, x, y, zv, state));
            if (state == "OK" && segStart < 0) segStart = i;
            if ((state == "GAP" || i == grid.Count - 1) && segStart >= 0)
            {
                int segEnd = state == "OK" ? i : i - 1;
                segments.Add($"[{F(grid[segStart])},{F(grid[segEnd])}]");
                segStart = -1;
            }
        }
        steps.Add($"gap split 세그먼트 {segments.Count}개: {string.Join(" ", segments)} (GAP은 빈 값 — 0 치환 금지).");

        var sections = new List<VwSectionPoint>();
        for (int i = 0; i < secStations.Count; i++)
        {
            double s = secStations[i];
            var (x, y) = InterpolateXY(anchors, s);
            var (dx, dy) = DirectionAt(anchors, s);
            double nx = -dy, ny = dx;
            sections.Add(new VwSectionPoint($"{req.FileStem}-sec{i:D3}-L", s, "L", req.LeftWidth, x + nx * req.LeftWidth, y + ny * req.LeftWidth));
            sections.Add(new VwSectionPoint($"{req.FileStem}-sec{i:D3}-R", s, "R", req.RightWidth, x - nx * req.RightWidth, y - ny * req.RightWidth));
        }
        steps.Add($"횡단 {secStations.Count}개소 × 좌/우 별개 ID {sections.Count}점(폭 L={F(req.LeftWidth)}/R={F(req.RightWidth)}).");

        var sbP = new StringBuilder();
        sbP.AppendLine("id,station,x,y,z,state");
        foreach (var p in profile)
            sbP.AppendLine($"{p.Id},{F(p.Station)},{F(p.X)},{F(p.Y)},{(p.Z.HasValue ? F(p.Z.Value) : "")},{p.State}");
        var sbS = new StringBuilder();
        sbS.AppendLine("id,station,side,offset,x,y");
        foreach (var sc in sections)
            sbS.AppendLine($"{sc.Id},{F(sc.Station)},{sc.Side},{F(sc.Offset)},{F(sc.X)},{F(sc.Y)}");
        var files = new List<VwFilePlan>
        {
            new VwFilePlan(req.FileStem + "_profile.csv", "PROFILE", sbP.ToString(), "PLANNED"),
            new VwFilePlan(req.FileStem + "_sections.csv", "SECTIONS", sbS.ToString(), "PLANNED"),
        };
        if (req.ViewerRequested)
            files.Add(new VwFilePlan(req.FileStem + "_viewer.txt", "VIEWER",
                "VIEWER_UNAVAILABLE: 뷰어 미동봉 — 종횡단 파일과 별도 상태(OPTIONAL_DEFERRED). 내보내기 차단은 아님.\n", "OPTIONAL_DEFERRED"));
        string manifest = BuildManifest(req, profile, sections, files, segments, rawOnly, "PLANNED");
        steps.Add($"파일 계획 {files.Count}건(각각 별도 완료 상태·기존 파일 존재 시 어댑터 FILE_EXISTS 거절). 표시 축척 H={F(req.DisplayHScale)}/V={F(req.DisplayVScale)}는 receipt만(물리값 미적용).");

        return new VwSectionResult(steps, errors, profile, sections, files, manifest, BuildReceipt(req, profile, segments, rawOnly));
    }

        public static string FinalizeManifest(VwSectionResult plan, IReadOnlyDictionary<string, string> writtenHashes)
    {
        string rev = "";
        foreach (var line in plan.Receipt.Split('\n'))
            if (line.StartsWith("revision=", StringComparison.Ordinal)) { rev = line.Substring(9).Trim(); break; }
        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine($"  \"revision\": \"{Escape(rev)}\",");
        sb.AppendLine("  \"files\": [");
        for (int i = 0; i < plan.Files.Count; i++)
        {
            var f = plan.Files[i];
            string state;
            if (f.Kind == "VIEWER") state = "OPTIONAL_DEFERRED";
            else if (writtenHashes != null && writtenHashes.TryGetValue(f.FileName, out var h) && !string.IsNullOrEmpty(h)) state = "READBACK_OK";
            else state = "FAILED";
            sb.AppendLine($"    {{ \"name\": \"{Escape(f.FileName)}\", \"kind\": \"{f.Kind}\", \"state\": \"{state}\", \"sha256\": \"{(writtenHashes != null && writtenHashes.TryGetValue(f.FileName, out var hh) ? hh : "")}\" }}{(i < plan.Files.Count - 1 ? "," : "")}");
        }
        sb.AppendLine("  ],");
        sb.AppendLine("  \"per_file_completion_separate\": true,");
        sb.AppendLine("  \"new_files_only\": true");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static (double X, double Y) InterpolateXY(IReadOnlyList<VwRouteAnchor> a, double s)
    {
        for (int i = 1; i < a.Count; i++)
        {
            if (s <= a[i].Station + Tol)
            {
                double span = a[i].Station - a[i - 1].Station;
                double r = span <= 0 ? 0 : (s - a[i - 1].Station) / span;
                return (a[i - 1].X + r * (a[i].X - a[i - 1].X), a[i - 1].Y + r * (a[i].Y - a[i - 1].Y));
            }
        }
        return (a[a.Count - 1].X, a[a.Count - 1].Y);
    }

    private static (double Dx, double Dy) DirectionAt(IReadOnlyList<VwRouteAnchor> a, double s)
    {
        for (int i = 1; i < a.Count; i++)
        {
            if (s <= a[i].Station + Tol)
            {
                double dx = a[i].X - a[i - 1].X, dy = a[i].Y - a[i - 1].Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                return len <= 0 ? (1, 0) : (dx / len, dy / len);
            }
        }
        double ddx = a[a.Count - 1].X - a[a.Count - 2].X, ddy = a[a.Count - 1].Y - a[a.Count - 2].Y;
        double dl = Math.Sqrt(ddx * ddx + ddy * ddy);
        return dl <= 0 ? (1, 0) : (ddx / dl, ddy / dl);
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string BuildManifest(VwExtractRequest req, IReadOnlyList<VwProfilePoint> profile, IReadOnlyList<VwSectionPoint> sections, IReadOnlyList<VwFilePlan> files, IReadOnlyList<string> segments, bool rawOnly, string state)
    {
        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine($"  \"revision\": \"{Escape(req.Revision)}\",");
        sb.AppendLine($"  \"source\": \"{req.Source}\",");
        sb.AppendLine($"  \"raw_only\": {(rawOnly ? "true" : "false")},");
        sb.AppendLine($"  \"profile_points\": {profile.Count},");
        sb.AppendLine($"  \"gap_segments\": [{string.Join(",", segments.Select(s => "\"" + s + "\""))}],");
        sb.AppendLine($"  \"section_points\": {sections.Count},");
        sb.AppendLine($"  \"display_hscale\": {F(req.DisplayHScale)}, \"display_vscale\": {F(req.DisplayVScale)},");
        sb.AppendLine("  \"physical_display_separated\": true,");
        sb.AppendLine("  \"files\": [");
        for (int i = 0; i < files.Count; i++)
            sb.AppendLine($"    {{ \"name\": \"{Escape(files[i].FileName)}\", \"kind\": \"{files[i].Kind}\", \"state\": \"{files[i].CompletionState}\" }}{(i < files.Count - 1 ? "," : "")}");
        sb.AppendLine("  ]");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static VwSectionResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족.");
        return new VwSectionResult(steps, errors, Array.Empty<VwProfilePoint>(), Array.Empty<VwSectionPoint>(), Array.Empty<VwFilePlan>(), "", "result=REFUSED");
    }

    private static string BuildReceipt(VwExtractRequest req, IReadOnlyList<VwProfilePoint> profile, IReadOnlyList<string> segments, bool rawOnly)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-271 VWSECTION RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"source={req.Source}");
        sb.AppendLine($"interval={F(req.Interval)} endpoint={req.Endpoint}");
        sb.AppendLine($"profile_points={profile.Count} gap_count={profile.Count(p => p.State == "GAP")}");
        sb.AppendLine($"gap_segments={string.Join(" ", segments)}");
        sb.AppendLine($"sections={req.SectionStations.Count} left={F(req.LeftWidth)} right={F(req.RightWidth)}");
        sb.AppendLine($"display_hscale={F(req.DisplayHScale)} display_vscale={F(req.DisplayVScale)} (표시 전용)");
        sb.AppendLine($"raw_only={(rawOnly ? "TRUE" : "FALSE")}");
        sb.AppendLine($"output_dir={req.OutputDir} stem={req.FileStem}");
        sb.AppendLine($"viewer={(req.ViewerRequested ? "OPTIONAL_DEFERRED" : "NOT_REQUESTED")}");
        sb.AppendLine("physical_display_separated=TRUE");
        sb.AppendLine("gap_split=TRUE (GAP 빈 값·0 치환 금지)");
        sb.AppendLine("datum_mix=FORBIDDEN");
        sb.AppendLine("z_interpolation=FORBIDDEN (명시 표본 정확 매칭만)");
        sb.AppendLine("cad_z_auto_update=DEFERRED");
        sb.AppendLine("route_physical_data=UNCHANGED");
        sb.AppendLine("per_file_completion_separate=TRUE");
        sb.AppendLine("new_files_only=TRUE");
        return sb.ToString();
    }
}