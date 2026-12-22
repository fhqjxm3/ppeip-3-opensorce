using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public enum DiagnosticSeverity { Error, Warning, Info }

public sealed record CadNetworkDiagnosticOptions(
    double SnapToleranceM = 0.05,
    double NearMissGapMaxM = 0.80,
    double MinSlopePct = 0.20,
    double MaxDropWithoutDropManholeM = 0.60,
    double MinCoverRoadM = 1.20,
    double DefaultMaxSpacingM = 75.0);

public sealed record DiagnosticIssueItem(
    int Index, string Code, string SeverityText, string Category, string TargetId,
    string LocationText, string Detail, string Suggestion, double? X, double? Y);

public sealed record DiagnosticSegmentSummary(
    int Index, string Handle, string ServiceMaterial, string DiameterText,
    double LengthM, double? SlopePct, string StatusText, string Detail,
    double? DeltaElevationM = null);

public sealed record CadNetworkDiagnosticReport(
    string SourceSummary, int PipeCount, int NodeCount, int ComponentCount,
    int ErrorCount, int WarningCount, bool Has3DElevation,
    IReadOnlyList<DiagnosticIssueItem> Issues,
    IReadOnlyList<DiagnosticSegmentSummary> Segments,
    IReadOnlyList<string> SummaryNotes);

public static class NetworkEngineeringDiagnostics
{
    private sealed class PipeGeometry
    {
        public int Index;
        public CadHydraulicPolyline Source = null!;
        public (double X, double Y, double Z)[] Points = Array.Empty<(double, double, double)>();
        public double Length2D;
        public double Length3D;
        public bool HasElevation;
        public int StartNode;
        public int EndNode;
        public double StartX => Points[0].X;
        public double StartY => Points[0].Y;
        public double StartZ => Points[0].Z;
        public double EndX => Points[Points.Length - 1].X;
        public double EndY => Points[Points.Length - 1].Y;
        public double EndZ => Points[Points.Length - 1].Z;
        public double? SlopePct => Length2D > 1e-12 ? (StartZ - EndZ) / Length2D * 100.0 : null;
    }

    private sealed class DisjointSet
    {
        private readonly int[] _parent;
        private readonly byte[] _rank;
        public DisjointSet(int size)
        {
            _parent = Enumerable.Range(0, size).ToArray();
            _rank = new byte[size];
        }
        public int Find(int value)
        {
            int root = value;
            while (_parent[root] != root) root = _parent[root];
            while (_parent[value] != value)
            {
                int next = _parent[value];
                _parent[value] = root;
                value = next;
            }
            return root;
        }
        public void Join(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra == rb) return;
            if (_rank[ra] < _rank[rb]) _parent[ra] = rb;
            else if (_rank[ra] > _rank[rb]) _parent[rb] = ra;
            else { _parent[rb] = ra; _rank[ra]++; }
        }
    }

    private sealed record IssueDraft(
        string Code, DiagnosticSeverity Severity, string Category, string TargetId,
        string LocationText, string Detail, string Suggestion, double? X, double? Y);

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static CadNetworkDiagnosticReport DiagnoseFromCadPolylines(
        IReadOnlyList<CadHydraulicPolyline> lines,
        IReadOnlyList<CadHydraulicNodePoint>? points = null,
        CadNetworkDiagnosticOptions? options = null,
        string sourceSummary = "")
    {
        CadNetworkDiagnosticOptions opt = Normalize(options ?? new CadNetworkDiagnosticOptions());
        var issues = new List<IssueDraft>();
        void Add(string code, DiagnosticSeverity severity, string category, string target,
            string location, string detail, string suggestion, double? x = null, double? y = null) =>
            issues.Add(new IssueDraft(code, severity, category, target, location, detail, suggestion, x, y));

        var pipes = new List<PipeGeometry>();
        if (lines != null)
        {
            foreach (CadHydraulicPolyline? line in lines)
            {
                if (line?.Points == null || line.Points.Count < 2) continue;
                var valid = line.Points.Where(p => IsFinite(p.X) && IsFinite(p.Y) && IsFinite(p.Z)).ToArray();
                if (valid.Length < 2) continue;
                double len2 = 0, len3 = 0;
                for (int i = 1; i < valid.Length; i++)
                {
                    double dx = valid[i].X - valid[i - 1].X;
                    double dy = valid[i].Y - valid[i - 1].Y;
                    double dz = valid[i].Z - valid[i - 1].Z;
                    len2 += Hypot(dx, dy);
                    len3 += Hypot(Hypot(dx, dy), dz);
                }
                double minZ = valid.Min(p => p.Z), maxZ = valid.Max(p => p.Z);
                bool hasElevation = valid.Any(p => Math.Abs(p.Z) > 1e-4) || maxZ - minZ > 1e-4;
                pipes.Add(new PipeGeometry
                {
                    Index = pipes.Count,
                    Source = line,
                    Points = valid,
                    Length2D = len2,
                    Length3D = len3,
                    HasElevation = hasElevation,
                });
            }
        }

        if (pipes.Count == 0)
        {
            Add("EMPTY_NETWORK", DiagnosticSeverity.Info, "입력", "", "—",
                "진단할 관로를 찾지 못했습니다.", "도면에서 관로를 선택하거나 번들 보고서를 여세요.");
            return FreezeReport(sourceSummary, 0, 0, 0, false, issues,
                Array.Empty<DiagnosticSegmentSummary>(), new[] { "관로 입력 없음" });
        }

        bool has3d = pipes.Any(p => p.HasElevation);
        int endpointCount = pipes.Count * 2;
        var clusters = new DisjointSet(endpointCount);
        for (int i = 0; i < endpointCount; i++)
        {
            var a = Endpoint(pipes, i);
            for (int j = i + 1; j < endpointCount; j++)
            {
                var b = Endpoint(pipes, j);
                if (Distance3D(a.X, a.Y, a.Z, b.X, b.Y, b.Z) <= opt.SnapToleranceM)
                    clusters.Join(i, j);
            }
        }
        foreach (PipeGeometry pipe in pipes)
        {
            pipe.StartNode = clusters.Find(pipe.Index * 2);
            pipe.EndNode = clusters.Find(pipe.Index * 2 + 1);
        }
        int nodeCount = pipes.SelectMany(p => new[] { p.StartNode, p.EndNode }).Distinct().Count();

        for (int i = 0; i < pipes.Count; i++)
        {
            PipeGeometry p = pipes[i];
            if (p.Length3D < 0.05)
                Add("ZERO_LENGTH", DiagnosticSeverity.Error, "기하", p.Source.Handle, PointText(p.StartX, p.StartY),
                    $"관로 연장이 {p.Length3D:0.00}m로 최소 기준 0.05m보다 짧습니다.",
                    "중복 정점이나 잘못된 축척을 확인하고 관로를 정리하세요.", p.StartX, p.StartY);

            for (int j = 0; j < i; j++)
            {
                PipeGeometry q = pipes[j];
                bool same = Distance3D(p.StartX, p.StartY, p.StartZ, q.StartX, q.StartY, q.StartZ) < 0.05
                    && Distance3D(p.EndX, p.EndY, p.EndZ, q.EndX, q.EndY, q.EndZ) < 0.05;
                bool reverse = Distance3D(p.StartX, p.StartY, p.StartZ, q.EndX, q.EndY, q.EndZ) < 0.05
                    && Distance3D(p.EndX, p.EndY, p.EndZ, q.StartX, q.StartY, q.StartZ) < 0.05;
                if (same || reverse)
                    Add("DUPLICATE_PIPE", DiagnosticSeverity.Error, "중복 관로", p.Source.Handle,
                        PointText((p.StartX + p.EndX) / 2.0, (p.StartY + p.EndY) / 2.0),
                        $"{p.Source.Handle}와 {q.Source.Handle}의 시종점이 같은 중복 관로입니다.",
                        "중복 선분과 연결 객체를 확인한 뒤 한 관로만 남기세요.", (p.StartX + p.EndX) / 2.0, (p.StartY + p.EndY) / 2.0);
            }

            if (p.HasElevation && p.EndZ > p.StartZ + 1e-9)
                Add("ADVERSE_SLOPE", DiagnosticSeverity.Error, "역구배", p.Source.Handle, PointText(p.EndX, p.EndY),
                    $"종점고가 시점고보다 {p.EndZ - p.StartZ:0.00}m 높습니다.",
                    "관로 방향과 시종점 관저고를 확인하세요.", p.EndX, p.EndY);
            else if (p.HasElevation && p.SlopePct.HasValue && p.SlopePct.Value >= 0 && p.SlopePct.Value < opt.MinSlopePct)
                Add("FLAT_SLOPE", DiagnosticSeverity.Warning, "완구배", p.Source.Handle, PointText(p.EndX, p.EndY),
                    $"구배 {p.SlopePct.Value:0.000}%가 최소 검토 기준 {opt.MinSlopePct:0.000}%보다 작습니다.",
                    "관저고, 관경, 유지관리 조건을 함께 검토하세요.", p.EndX, p.EndY);

            CheckSpacing(p, opt, Add);
        }

        if (!has3d)
            Add("2D_NO_ELEVATION", DiagnosticSeverity.Info, "표고", "", "—",
                "2D 평면선 — Z 표고 없음: 역구배 검사는 3D 폴리선 또는 번들/종단 연동 시 수행됩니다.",
                "3D 관저고 또는 검토 번들을 연결하면 종단 구배를 확인할 수 있습니다.");

        for (int i = 0; i < endpointCount; i++)
        {
            var a = Endpoint(pipes, i);
            for (int j = i + 1; j < endpointCount; j++)
            {
                var b = Endpoint(pipes, j);
                if (i / 2 == j / 2) continue;
                double distance = Distance3D(a.X, a.Y, a.Z, b.X, b.Y, b.Z);
                if (distance <= opt.SnapToleranceM || distance > opt.NearMissGapMaxM) continue;
                double x = (a.X + b.X) / 2.0, y = (a.Y + b.Y) / 2.0;
                Add("SNAP_GAP", DiagnosticSeverity.Error, "스냅 단절", pipes[i / 2].Source.Handle,
                    PointText(x, y),
                    $"{pipes[i / 2].Source.Handle} · {pipes[j / 2].Source.Handle} 끝점 간격이 {distance:0.00}m입니다.",
                    "두 끝점을 공통 절점에 스냅하고 관망 연결을 확인하세요.", x, y);
            }
        }

        if (points != null)
        {
            foreach (CadHydraulicNodePoint? point in points)
            {
                if (point == null || !IsFinite(point.X) || !IsFinite(point.Y)) continue;
                double nearest = double.PositiveInfinity;
                foreach (PipeGeometry pipe in pipes)
                    nearest = Math.Min(nearest, DistanceToPolyline(point.X, point.Y, point.Z, pipe.Points));
                if (nearest > opt.SnapToleranceM && nearest <= opt.NearMissGapMaxM)
                    Add("SNAP_GAP", DiagnosticSeverity.Error, "스냅 단절", point.Handle, PointText(point.X, point.Y),
                        $"절점과 가장 가까운 관로 사이가 {nearest:0.00}m 떨어져 있습니다.",
                        "절점 또는 관로를 스냅 허용 거리 안에 정합하세요.", point.X, point.Y);
                if (nearest > opt.SnapToleranceM)
                    Add("ISOLATED_NODE", DiagnosticSeverity.Warning, "고립 절점", point.Handle, PointText(point.X, point.Y),
                        $"절점에서 가장 가까운 관로까지 {nearest:0.00}m입니다.",
                        "잘못된 POINT 객체인지 확인하거나 관망에 연결하세요.", point.X, point.Y);
            }
        }

        for (int i = 0; i < pipes.Count; i++)
        {
            PipeGeometry branch = pipes[i];
            foreach (var endpoint in new[] { (X: branch.StartX, Y: branch.StartY, Z: branch.StartZ), (X: branch.EndX, Y: branch.EndY, Z: branch.EndZ) })
            {
                for (int j = 0; j < pipes.Count; j++)
                {
                    if (i == j) continue;
                    PipeGeometry trunk = pipes[j];
                    for (int k = 1; k < trunk.Points.Length; k++)
                    {
                        var a = trunk.Points[k - 1];
                        var b = trunk.Points[k];
                        double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
                        double lenSq = dx * dx + dy * dy + dz * dz;
                        if (lenSq <= 1e-12) continue;
                        double t = ((endpoint.X - a.X) * dx + (endpoint.Y - a.Y) * dy + (endpoint.Z - a.Z) * dz) / lenSq;
                        double length = Math.Sqrt(lenSq);
                        if (t <= 0 || t >= 1 || Math.Min(t, 1 - t) * length < 0.10) continue;
                        double x = a.X + t * dx, y = a.Y + t * dy, z = a.Z + t * dz;
                        if (Distance3D(endpoint.X, endpoint.Y, endpoint.Z, x, y, z) > opt.SnapToleranceM) continue;
                        bool alreadyVertex = trunk.Points.Any(v => Distance3D(endpoint.X, endpoint.Y, endpoint.Z, v.X, v.Y, v.Z) <= opt.SnapToleranceM);
                        if (alreadyVertex) continue;
                        Add("T_JUNCTION_UNSPLIT", DiagnosticSeverity.Warning, "미분할 T분기", branch.Source.Handle,
                            PointText(x, y),
                            $"{branch.Source.Handle} 끝점이 {trunk.Source.Handle} 선분 내부에 연결점 없이 닿아 있습니다.",
                            "본관을 접속 위치에서 분할하고 공통 절점으로 연결하세요.", x, y);
                    }
                }
            }
        }

        CheckDiameterReductions(pipes, Add);
        List<List<int>> components = Components(pipes);
        if (components.Count > 1)
        {
            int main = components.OrderByDescending(c => c.Count).ThenBy(c => c.Min()).First().Count;
            foreach (List<int> component in components.OrderByDescending(c => c.Count).ThenBy(c => c.Min()).Skip(1))
            {
                PipeGeometry first = pipes[component[0]];
                Add("DISCONNECTED_COMPONENT", DiagnosticSeverity.Warning, "분리 계통",
                    string.Join(",", component.Select(i => pipes[i].Source.Handle)), PointText(first.StartX, first.StartY),
                    $"주 계통({main}개 관로)과 분리된 계통이 {component.Count}개 관로로 구성되어 있습니다.",
                    "도면 누락 구간, 끝점 정합, 독립 계통 여부를 확인하세요.", first.StartX, first.StartY);
            }
        }

        var severityByPipe = issues.Where(i => !string.IsNullOrEmpty(i.TargetId))
            .GroupBy(i => i.TargetId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(i => i.Severity).First().Severity, StringComparer.Ordinal);
        var segments = pipes.Select(p =>
        {
            severityByPipe.TryGetValue(p.Source.Handle, out DiagnosticSeverity severity);
            string status = !severityByPipe.ContainsKey(p.Source.Handle) ? "정상"
                : severity == DiagnosticSeverity.Error ? "오류"
                : severity == DiagnosticSeverity.Warning ? "경고" : "정보";
            string detail = p.HasElevation && p.SlopePct.HasValue
                ? $"길이 {p.Length3D:0.00}m · 구배 {p.SlopePct.Value:0.000}%"
                : $"길이 {p.Length3D:0.00}m · 표고 미제공";
            return new DiagnosticSegmentSummary(p.Index + 1, p.Source.Handle,
                p.Source.PipeMaterial ?? p.Source.Service?.ToString() ?? "—",
                p.Source.DiameterMm.HasValue ? "D" + p.Source.DiameterMm.Value.ToString(Inv) : "—",
                p.Length3D, p.HasElevation ? p.SlopePct : null, status, detail,
                DeltaElevationM: p.HasElevation && p.Points.Length >= 2
                    ? p.Points[p.Points.Length - 1].Z - p.Points[0].Z
                    : null);
        }).ToList();

        var notes = new List<string>
        {
            has3d ? "3D 표고값으로 종단 구배를 검사했습니다." : "도면이 2D 평면선이므로 종단 구배는 판정하지 않았습니다.",
            $"스냅 허용 거리 {opt.SnapToleranceM:0.00}m · 미세 단절 검색 거리 {opt.NearMissGapMaxM:0.00}m",
        };
        if (sourceSummary.Length > 0) notes.Insert(0, sourceSummary);
        return FreezeReport(sourceSummary, pipes.Count, nodeCount, components.Count, has3d, issues, segments, notes);
    }

    public static CadNetworkDiagnosticReport DiagnoseFromReports(
        NetworkReport net, RouteReport route, DiagnosticsReport profile,
        CadNetworkDiagnosticOptions? options = null)
    {
        CadNetworkDiagnosticOptions opt = Normalize(options ?? new CadNetworkDiagnosticOptions());
        var issues = new List<IssueDraft>();
        void Add(string code, DiagnosticSeverity severity, string category, string target, string detail, string suggestion) =>
            issues.Add(new IssueDraft(code, severity, category, target, target.Length == 0 ? "—" : target,
                detail, suggestion, null, null));

        foreach (MissingEndpoint item in net.MissingEndpoints)
            Add("MISSING_ENDPOINT", DiagnosticSeverity.Error, "미접속 단부", item.LinkId,
                $"관로 {item.LinkId}의 {item.Endpoint} 끝점 '{item.NodeId}'가 관망에 없습니다.", "관망 절점 목록과 관로 시작·끝 ID를 맞추세요.");
        foreach (IReadOnlyList<string> group in net.ParallelLinks)
            Add("PARALLEL_LINKS", DiagnosticSeverity.Warning, "병렬 관로", string.Join(",", group),
                "같은 두 절점을 잇는 관로가 여러 개 있습니다.", "의도된 복선인지 중복 관로인지 확인하세요.");
        foreach (string id in net.SelfLoops)
            Add("SELF_LOOP", DiagnosticSeverity.Warning, "동일 절점 순환", id,
                $"관로 {id}의 시작 절점과 끝 절점이 같습니다.", "관로의 시작·끝 ID를 확인하세요.");
        foreach (string id in net.IsolatedNodes)
            Add("ISOLATED_NODE", DiagnosticSeverity.Warning, "고립 절점", id,
                $"절점 {id}에 연결된 관로가 없습니다.", "관망에 포함할 절점인지 확인하세요.");
        foreach (RouteBreak item in route.Breaks)
            Add("ROUTE_BREAK", DiagnosticSeverity.Error, "노선 연결 단절",
                $"{item.EndNode} → {item.NextStartNode}",
                $"노선 {item.AfterOccurrenceIndex + 1}번 구간 뒤에서 {item.EndNode}와 {item.NextStartNode}가 연결되지 않았습니다.",
                "선택 노선의 순서와 각 구간 방향을 확인하세요.");

        var segmentIssues = new Dictionary<int, DiagnosticSeverity>();
        foreach (DiagnosticSegment segment in profile.Segments)
        {
            if (segment.SlopeRatio.Status == "CALCULATED" && TryNumber(segment.SlopeRatio.Value, out double ratio))
            {
                if (ratio < 0)
                {
                    Add("ADVERSE_SLOPE", DiagnosticSeverity.Error, "역구배", segment.LinkId,
                        $"구간 {segment.LinkId}의 종점고가 시점고보다 {Math.Abs(ratio * ToMeters(ParseLength(segment.Length), profile.Profile.DistanceUnit)):0.00}m 높습니다.",
                        "구간 방향과 시종점 관저고를 확인하세요.");
                    segmentIssues[segment.OccurrenceIndex] = DiagnosticSeverity.Error;
                }
                else if (ratio * 100.0 < opt.MinSlopePct)
                {
                    Add("FLAT_SLOPE", DiagnosticSeverity.Warning, "완구배", segment.LinkId,
                        $"구간 {segment.LinkId}의 구배 {ratio * 100.0:0.000}%가 최소 검토 기준보다 낮습니다.",
                        "관저고와 관경을 확인하고 퇴적 위험을 검토하세요.");
                    segmentIssues[segment.OccurrenceIndex] = DiagnosticSeverity.Warning;
                }
            }
            if (segment.DeltaDetail.Status == "MISSING")
                Add("MISSING_ELEVATION", DiagnosticSeverity.Warning, "표고 누락", segment.LinkId,
                    $"구간 {segment.LinkId}의 관저고 표고가 없어 종단 차이를 계산할 수 없습니다.",
                    "시점과 종점의 관저고를 번들에 추가하세요.");
        }

        foreach (DiagnosticVisit visit in profile.Visits)
        {
            if (visit.OutgoingMinusIncoming.Status == "CALCULATED"
                && TryNumber(visit.OutgoingMinusIncoming.Value, out double step)
                && ToMeters(step, profile.Profile.VerticalUnit) < -opt.MaxDropWithoutDropManholeM)
                Add("DROP_MANHOLE_CHECK", DiagnosticSeverity.Warning, "부관 검토", visit.NodeId,
                    $"절점 {visit.NodeId}의 유출 관저고가 유입보다 {Math.Abs(ToMeters(step, profile.Profile.VerticalUnit)):0.00}m 낮습니다.",
                    "단차와 관경 조건에 맞는 부관 설치 필요성을 검토하세요.");

            if (visit.GroundMinusOutgoingInvert.Status == "CALCULATED"
                && TryNumber(visit.GroundMinusOutgoingInvert.Value, out double cover)
                && ToMeters(cover, profile.Profile.VerticalUnit) < opt.MinCoverRoadM)
                Add("MIN_COVER_FAIL", DiagnosticSeverity.Error, "최소토피 미달", visit.NodeId,
                    $"절점 {visit.NodeId}의 지표면부터 유출 관저까지 깊이가 {ToMeters(cover, profile.Profile.VerticalUnit):0.00}m로 최소 기준 {opt.MinCoverRoadM:0.00}m보다 작습니다.",
                    "지표고·관저고와 관 상단 기준 토피를 확인하세요.");
        }

        var segmentRows = profile.Segments.Select(s =>
        {
            segmentIssues.TryGetValue(s.OccurrenceIndex, out DiagnosticSeverity severity);
            string status = segmentIssues.ContainsKey(s.OccurrenceIndex)
                ? severity == DiagnosticSeverity.Error ? "오류" : "경고"
                : s.SlopeRatio.Status == "CALCULATED" ? "검토 완료" : "표고 미제공";
            double? slope = s.SlopeRatio.Status == "CALCULATED" && TryNumber(s.SlopeRatio.Value, out double ratio)
                ? ratio * 100.0 : (double?)null;
            return new DiagnosticSegmentSummary(s.OccurrenceIndex + 1, s.LinkId, "—", "—",
                ToMeters(ParseLength(s.Length), profile.Profile.DistanceUnit), slope, status,
                s.DeltaDetail.Status == "CALCULATED" ? $"표고차 {s.DeltaDetail.Value}" : s.DeltaDetail.Status);
        }).ToList();
        var notes = new List<string>
        {
            $"검토 번들 · 분리 계통 수 {net.Components.Count}개 · 선택 노선 {route.Status}",
            $"거리/표고 단위 {profile.Profile.DistanceUnit}/{profile.Profile.VerticalUnit}",
        };
        return FreezeReport("검토 번들", segmentRows.Select(s => s.Handle).Distinct(StringComparer.Ordinal).Count(),
            net.Components.Sum(c => c.Count), net.Components.Count, profile.Segments.Any(s => s.SlopeRatio.Status == "CALCULATED"),
            issues, segmentRows, notes);
    }

    public static EngineeringPreviewScene BuildPreviewScene(
        IReadOnlyList<CadHydraulicPolyline> lines, CadNetworkDiagnosticReport report)
    {
        var source = (lines ?? Array.Empty<CadHydraulicPolyline>())
            .Where(l => l?.Points != null && l.Points.Count >= 2)
            .Select(l => (Line: l, Points: l.Points.Where(p => IsFinite(p.X) && IsFinite(p.Y)).ToArray()))
            .Where(x => x.Points.Length >= 2).ToList();
        if (source.Count == 0)
            return EmptyScene(report);

        double minX = source.SelectMany(x => x.Points).Min(p => p.X);
        double maxX = source.SelectMany(x => x.Points).Max(p => p.X);
        double minY = source.SelectMany(x => x.Points).Min(p => p.Y);
        double maxY = source.SelectMany(x => x.Points).Max(p => p.Y);
        double span = Math.Max(maxX - minX, maxY - minY);
        if (span < 1e-9) span = 1.0;
        (double X, double Y) Normalize(double x, double y) =>
            (50.0 + (x - minX) / span * 900.0, 950.0 - (y - minY) / span * 900.0);

        var issueByPipe = report.Issues.Where(i => !string.IsNullOrEmpty(i.TargetId) && i.X.HasValue && i.Y.HasValue)
            .GroupBy(i => i.TargetId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(i => SeverityRank(i.SeverityText)).First(), StringComparer.Ordinal);
        var drawn = new List<PreviewLine>();
        var labels = new List<PreviewLabel>();
        int labelCount = 0;
        int shapeBudget = EngineeringPreviewLimits.MaxShapes;
        int totalSegments = source.Sum(x => x.Points.Length - 1);
        int lineBudget = Math.Max(0, shapeBudget - Math.Min(report.Issues.Count, 40));
        foreach (var item in source)
        {
            PreviewIssueColor(issueByPipe.TryGetValue(item.Line.Handle, out DiagnosticIssueItem? issue) ? issue : null,
                out string color, out double thickness);
            for (int i = 1; i < item.Points.Length && drawn.Count < lineBudget; i++)
            {
                var a = Normalize(item.Points[i - 1].X, item.Points[i - 1].Y);
                var b = Normalize(item.Points[i].X, item.Points[i].Y);
                drawn.Add(new PreviewLine(a.X, a.Y, b.X, b.Y, color, thickness, PreserveColor: true));
            }
            if (labelCount < EngineeringPreviewLimits.MaxLabels)
            {
                var mid = Normalize(item.Points[item.Points.Length / 2].X, item.Points[item.Points.Length / 2].Y);
                string text = item.Line.DiameterMm.HasValue
                    ? $"{item.Line.Handle} · D{item.Line.DiameterMm.Value}"
                    : item.Line.Handle;
                labels.Add(new PreviewLabel(mid.X, mid.Y - 5, text, "#E6EDF3", 10.0));
                labelCount++;
            }
        }

        var circles = new List<PreviewCircle>();
        foreach (DiagnosticIssueItem issue in report.Issues.Where(i => i.X.HasValue && i.Y.HasValue))
        {
            if (drawn.Count + circles.Count >= shapeBudget) break;
            var pos = Normalize(issue.X!.Value, issue.Y!.Value);
            bool error = issue.SeverityText == "오류";
            string color = error ? "#DC2626" : "#D97706";
            circles.Add(new PreviewCircle(pos.X, pos.Y, 7.0, color, null, 2.0, true));
            if (labelCount < EngineeringPreviewLimits.MaxLabels)
            {
                labels.Add(new PreviewLabel(pos.X + 8, pos.Y - 8, ShortTag(issue.Code), color, 9.0, true));
                labelCount++;
            }
        }

        int rendered = drawn.Count + circles.Count;
        bool truncated = totalSegments + report.Issues.Count > rendered;
        var after = new PreviewLayerSet(drawn, Array.Empty<PreviewRect>(), circles,
            Array.Empty<PreviewPolygon>(), labels);
        var before = EmptyLayer();
        var badges = new[]
        {
            new PreviewKpiBadge("오류", report.ErrorCount.ToString(Inv), IsError: report.ErrorCount > 0),
            new PreviewKpiBadge("경고", report.WarningCount.ToString(Inv), IsWarning: report.WarningCount > 0),
            new PreviewKpiBadge("관로", report.PipeCount.ToString(Inv)),
            new PreviewKpiBadge("분리 계통 수", report.ComponentCount.ToString(Inv), IsWarning: report.ComponentCount > 1),
        };
        return new EngineeringPreviewScene("관망 2D 진단도", report.SourceSummary,
            0, 0, 1000, 1000, before, after, badges, truncated,
            totalSegments + report.Issues.Count, rendered);
    }

    private static void CheckSpacing(PipeGeometry p, CadNetworkDiagnosticOptions opt,
        Action<string, DiagnosticSeverity, string, string, string, string, string, double?, double?> add)
    {
        double limit = !p.Source.DiameterMm.HasValue ? opt.DefaultMaxSpacingM
            : p.Source.DiameterMm.Value <= 600 ? 75.0
            : p.Source.DiameterMm.Value <= 1000 ? 100.0 : 150.0;
        for (int i = 1; i < p.Points.Length; i++)
        {
            var a = p.Points[i - 1]; var b = p.Points[i];
            double distance = Distance2D(a.X, a.Y, b.X, b.Y);
            if (distance <= limit) continue;
            double x = (a.X + b.X) / 2.0, y = (a.Y + b.Y) / 2.0;
            add("EXCESS_SPACING", DiagnosticSeverity.Warning, "맨홀 간격", p.Source.Handle,
                PointText(x, y), $"연속 절점 사이가 {distance:0.0}m로 최대 검토 간격 {limit:0}m를 초과합니다.",
                "관경별 맨홀 설치 간격과 굴곡·접합 위치를 검토하세요.", x, y);
        }
    }

    private static void CheckDiameterReductions(List<PipeGeometry> pipes,
        Action<string, DiagnosticSeverity, string, string, string, string, string, double?, double?> add)
    {
        var incident = new Dictionary<int, List<(PipeGeometry Pipe, bool Incoming, double X, double Y)>>();
        foreach (PipeGeometry p in pipes.Where(p => p.Source.DiameterMm.HasValue))
        {
            bool forward = Math.Abs(p.StartZ - p.EndZ) <= 1e-4 || p.StartZ >= p.EndZ;
            AddIncident(p.StartNode, p, incoming: !forward, p.StartX, p.StartY);
            AddIncident(p.EndNode, p, incoming: forward, p.EndX, p.EndY);
        }
        foreach (var node in incident)
        {
            var incoming = node.Value.Where(x => x.Incoming).ToArray();
            var outgoing = node.Value.Where(x => !x.Incoming).ToArray();
            foreach (var from in incoming)
            foreach (var to in outgoing)
            {
                if (from.Pipe.Index == to.Pipe.Index) continue;
                if (from.Pipe.Source.DiameterMm.GetValueOrDefault() <= to.Pipe.Source.DiameterMm.GetValueOrDefault()) continue;
                double x = (from.X + to.X) / 2.0, y = (from.Y + to.Y) / 2.0;
                add("DIAMETER_REDUCTION", DiagnosticSeverity.Error, "하류 관경 축소", to.Pipe.Source.Handle,
                    PointText(x, y),
                    $"D{from.Pipe.Source.DiameterMm} → D{to.Pipe.Source.DiameterMm} 하류 축소: KDS 61 관경 확대 원칙 위배.",
                    "접속부 상·하류 관경과 유향을 검토하세요.", x, y);
            }
        }
        void AddIncident(int node, PipeGeometry pipe, bool incoming, double x, double y)
        {
            if (!incident.TryGetValue(node, out var list)) { list = new List<(PipeGeometry, bool, double, double)>(); incident[node] = list; }
            list.Add((pipe, incoming, x, y));
        }
    }

    private static List<List<int>> Components(List<PipeGeometry> pipes)
    {
        var nodePipes = new Dictionary<int, List<int>>();
        for (int i = 0; i < pipes.Count; i++)
        {
            foreach (int node in new[] { pipes[i].StartNode, pipes[i].EndNode })
            {
                if (!nodePipes.TryGetValue(node, out var list)) { list = new List<int>(); nodePipes[node] = list; }
                list.Add(i);
            }
        }
        var unseen = new HashSet<int>(Enumerable.Range(0, pipes.Count));
        var result = new List<List<int>>();
        while (unseen.Count > 0)
        {
            int first = unseen.Min();
            unseen.Remove(first);
            var queue = new Queue<int>(); queue.Enqueue(first);
            var component = new List<int>();
            while (queue.Count > 0)
            {
                int index = queue.Dequeue(); component.Add(index);
                foreach (int node in new[] { pipes[index].StartNode, pipes[index].EndNode })
                    foreach (int other in nodePipes[node])
                        if (unseen.Remove(other)) queue.Enqueue(other);
            }
            result.Add(component);
        }
        return result;
    }

    private static CadNetworkDiagnosticReport FreezeReport(string source, int pipes, int nodes, int components,
        bool has3d, IReadOnlyList<IssueDraft> issues, IReadOnlyList<DiagnosticSegmentSummary> segments,
        IReadOnlyList<string> notes)
    {
        var frozen = issues.Select((i, index) => new DiagnosticIssueItem(index + 1, i.Code,
            i.Severity switch { DiagnosticSeverity.Error => "오류", DiagnosticSeverity.Warning => "경고", _ => "정보" },
            i.Category, i.TargetId, i.LocationText, i.Detail, i.Suggestion, i.X, i.Y)).ToList();
        return new CadNetworkDiagnosticReport(source, pipes, nodes, components,
            issues.Count(i => i.Severity == DiagnosticSeverity.Error),
            issues.Count(i => i.Severity == DiagnosticSeverity.Warning), has3d, frozen, segments, notes);
    }

    private static CadNetworkDiagnosticOptions Normalize(CadNetworkDiagnosticOptions o) => new(
        Positive(o.SnapToleranceM, 0.05),
        Math.Max(Positive(o.NearMissGapMaxM, 0.80), Positive(o.SnapToleranceM, 0.05)),
        Positive(o.MinSlopePct, 0.20),
        Positive(o.MaxDropWithoutDropManholeM, 0.60),
        Positive(o.MinCoverRoadM, 1.20),
        Positive(o.DefaultMaxSpacingM, 75.0));

    private static double Positive(double value, double fallback) => IsFinite(value) && value > 0 ? value : fallback;
    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    private static double Hypot(double a, double b) => Math.Sqrt(a * a + b * b);
    private static double Distance2D(double x1, double y1, double x2, double y2) => Hypot(x1 - x2, y1 - y2);
    private static double Distance3D(double x1, double y1, double z1, double x2, double y2, double z2) =>
        Hypot(Distance2D(x1, y1, x2, y2), z1 - z2);
    private static (double X, double Y, double Z) Endpoint(List<PipeGeometry> pipes, int index)
    {
        PipeGeometry pipe = pipes[index / 2];
        return index % 2 == 0 ? (pipe.StartX, pipe.StartY, pipe.StartZ) : (pipe.EndX, pipe.EndY, pipe.EndZ);
    }
    private static string PointText(double x, double y) => $"({x.ToString("0.00", Inv)}, {y.ToString("0.00", Inv)})";
    private static double DistanceToPolyline(double x, double y, double z, (double X, double Y, double Z)[] points)
    {
        double best = double.PositiveInfinity;
        for (int i = 1; i < points.Length; i++)
        {
            var a = points[i - 1]; var b = points[i];
            double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
            double lengthSq = dx * dx + dy * dy + dz * dz;
            double t = lengthSq <= 1e-12 ? 0 : ((x - a.X) * dx + (y - a.Y) * dy + (z - a.Z) * dz) / lengthSq;
            t = Math.Max(0, Math.Min(1, t));
            best = Math.Min(best, Distance3D(x, y, z, a.X + t * dx, a.Y + t * dy, a.Z + t * dz));
        }
        return best;
    }
    private static bool TryNumber(string? value, out double result) =>
        double.TryParse(value, NumberStyles.Float, Inv, out result) && IsFinite(result);
    private static double ParseLength(string? value) => TryNumber(value, out double result) ? result : 0.0;
    private static double ToMeters(double value, string unit) => unit switch
    {
        "mm" => value * 0.001,
        "cm" => value * 0.01,
        "ft" => value * 0.3048,
        "in" => value * 0.0254,
        _ => value,
    };
    private static int SeverityRank(string text) => text == "오류" ? 0 : text == "경고" ? 1 : 2;
    private static void PreviewIssueColor(DiagnosticIssueItem? issue, out string color, out double thickness)
    {
        if (issue?.SeverityText == "오류") { color = "#DC2626"; thickness = 2.6; }
        else if (issue?.SeverityText == "경고") { color = "#D97706"; thickness = 2.0; }
        else { color = "#2563EB"; thickness = 1.6; }
    }
    private static string ShortTag(string code) => code switch
    {
        "SNAP_GAP" => "스냅단절",
        "ADVERSE_SLOPE" => "역구배",
        "DIAMETER_REDUCTION" => "관경축소",
        "T_JUNCTION_UNSPLIT" => "T분기",
        "FLAT_SLOPE" => "완구배",
        _ => code,
    };
    private static PreviewLayerSet EmptyLayer() => new(Array.Empty<PreviewLine>(), Array.Empty<PreviewRect>(),
        Array.Empty<PreviewCircle>(), Array.Empty<PreviewPolygon>(), Array.Empty<PreviewLabel>());
    private static EngineeringPreviewScene EmptyScene(CadNetworkDiagnosticReport report) => new(
        "관망 2D 진단도", report.SourceSummary, 0, 0, 1000, 1000, EmptyLayer(), EmptyLayer(),
        Array.Empty<PreviewKpiBadge>(), false, 0, 0);
}
