using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using PPAP.Swmm;

namespace ppiep.Core;

public sealed record CadHydraulicPolyline(
    string Handle,
    IReadOnlyList<(double X, double Y, double Z)> Points,
    int? DiameterMm = null,
    string? Layer = null,
    PlanPipeService? Service = null,
    string? PipeMaterial = null);

public sealed record CadHydraulicNodePoint(
    string Handle,
    double X,
    double Y,
    double Z,
    string? PreferredId = null);

public sealed record CadToSwmmOptions(
    double SnapTolerance = 0.05,
    int DefaultDiameterMm = 400,
    double DefaultManningN = 0.013,
    double DefaultSlope = 0.005,
    double BaseOutfallElevationM = 20.0,
    double DefaultCoverDepthM = 2.0,
    double DesignRainPeakMmHr = 35.0,
    double CatchmentAreaHa = 2.0);

public sealed record CadToSwmmResult(
    bool Success,
    string InpText,
    int JunctionCount,
    int OutfallCount,
    int ConduitCount,
    bool UsedAssumedElevations,
    string Summary,
    IReadOnlyList<string> Warnings,
    string? ErrorMessage = null);

public static class CadToSwmmInpBuilder
{
    private sealed class NodeRec
    {
        public int Index;
        public double X;
        public double Y;
        public double Z;
        public bool IsOutfall;
        public double InvertElev;
        public double MaxDepth;
        public string Id = "";
    }

    private sealed class EdgeRec
    {
        public int From;
        public int To;
        public double LengthM;
        public int DiameterMm;
        public double RoughnessN;
        public string Id = "";
    }

    public static CadToSwmmResult BuildFromCadPolylines(
        IReadOnlyList<CadHydraulicPolyline>? lines,
        IReadOnlyList<CadHydraulicNodePoint>? points = null,
        CadToSwmmOptions? options = null)
    {
        CadToSwmmOptions opt = options ?? new CadToSwmmOptions();
        double snapTol = Math.Max(1e-4, opt.SnapTolerance);
        double snapTolSq = snapTol * snapTol;
        int defaultDiam = ClampInt(opt.DefaultDiameterMm, 200, 5000);
        double manningN = opt.DefaultManningN > 0.001 && opt.DefaultManningN < 0.2 ? opt.DefaultManningN : 0.013;
        double slope = opt.DefaultSlope > 0.0001 && opt.DefaultSlope < 0.2 ? opt.DefaultSlope : 0.005;
        double baseElev = IsFinite(opt.BaseOutfallElevationM) ? opt.BaseOutfallElevationM : 20.0;
        double coverDepth = opt.DefaultCoverDepthM >= 1.0 && opt.DefaultCoverDepthM <= 20.0 ? opt.DefaultCoverDepthM : 2.0;
        double rainPeak = opt.DesignRainPeakMmHr >= 1.0 && opt.DesignRainPeakMmHr <= 300.0 ? opt.DesignRainPeakMmHr : 35.0;

        if (lines == null || lines.Count == 0)
            return Fail("도면에서 관로(폴리선·선)를 1개 이상 찾지 못했습니다.");

        var rawNodes = new List<NodeRec>();
        int FindOrAddNode(double x, double y, double z)
        {
            double cleanZ = IsFinite(z) ? z : 0.0;
            for (int i = 0; i < rawNodes.Count; i++)
            {
                double dx = rawNodes[i].X - x;
                double dy = rawNodes[i].Y - y;
                if (dx * dx + dy * dy <= snapTolSq)
                    return i;
            }
            int idx = rawNodes.Count;
            rawNodes.Add(new NodeRec { Index = idx, X = x, Y = y, Z = cleanZ });
            return idx;
        }

        if (points != null)
        {
            foreach (var pt in points)
            {
                if (pt == null || !IsFinite(pt.X) || !IsFinite(pt.Y)) continue;
                FindOrAddNode(pt.X, pt.Y, pt.Z);
            }
        }

        var rawEdges = new List<EdgeRec>();
        var seenPairs = new HashSet<long>();
        foreach (var line in lines)
        {
            if (line?.Points == null || line.Points.Count < 2) continue;
            int diam = ClampInt(line.DiameterMm ?? defaultDiam, 200, 5000);
            double lineN = !string.IsNullOrWhiteSpace(line.PipeMaterial)
                ? PlanPipeMetadata.ResolveManningN(line.PipeMaterial)
                : manningN;
            for (int i = 0; i < line.Points.Count - 1; i++)
            {
                var a = line.Points[i];
                var b = line.Points[i + 1];
                if (!IsFinite(a.X) || !IsFinite(a.Y) || !IsFinite(b.X) || !IsFinite(b.Y)) continue;
                double segLen = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                if (segLen < 0.05) continue;

                int u = FindOrAddNode(a.X, a.Y, a.Z);
                int v = FindOrAddNode(b.X, b.Y, b.Z);
                if (u == v) continue;

                int lo = Math.Min(u, v);
                int hi = Math.Max(u, v);
                long pairKey = ((long)lo << 32) | (uint)hi;
                if (!seenPairs.Add(pairKey)) continue;

                rawEdges.Add(new EdgeRec
                {
                    From = u,
                    To = v,
                    LengthM = Math.Max(1.0, segLen),
                    DiameterMm = diam,
                    RoughnessN = lineN,
                });
            }
        }

        if (rawEdges.Count == 0)
            return Fail("유효한 관로 선분(길이 0.05m 이상)을 찾지 못했습니다.");

        var oldToNew = new Dictionary<int, int>();
        var nodes = new List<NodeRec>();
        int MapNode(int oldIdx)
        {
            if (oldToNew.TryGetValue(oldIdx, out int mapped)) return mapped;
            var src = rawNodes[oldIdx];
            int ni = nodes.Count;
            nodes.Add(new NodeRec { Index = ni, X = src.X, Y = src.Y, Z = src.Z });
            oldToNew[oldIdx] = ni;
            return ni;
        }

        var edges = new List<EdgeRec>(rawEdges.Count);
        foreach (var e in rawEdges)
        {
            edges.Add(new EdgeRec
            {
                From = MapNode(e.From),
                To = MapNode(e.To),
                LengthM = e.LengthM,
                DiameterMm = e.DiameterMm,
                RoughnessN = e.RoughnessN > 0.001 ? e.RoughnessN : manningN,
            });
        }

        if (nodes.Count < 2)
            return Fail("수리해석을 수행하려면 절점이 최소 2개 이상 필요합니다.");

        double minZ = nodes.Min(n => n.Z);
        double maxZ = nodes.Max(n => n.Z);
        bool has3DZ = (maxZ - minZ) > 0.05;
        var warnings = new List<string>();
        if (!has3DZ)
            warnings.Add("2D 평면 도면 — 기준 구배 0.5% 임시 관저고 자동 산정");

        if (has3DZ)
        {
            foreach (var e in edges)
            {
                if (nodes[e.From].Z < nodes[e.To].Z - 1e-4)
                {
                    int tmp = e.From;
                    e.From = e.To;
                    e.To = tmp;
                }
            }
        }

        var adj = new List<int>[nodes.Count];
        for (int i = 0; i < nodes.Count; i++) adj[i] = new List<int>();
        for (int ei = 0; ei < edges.Count; ei++)
        {
            adj[edges[ei].From].Add(ei);
            adj[edges[ei].To].Add(ei);
        }

        var visited = new bool[nodes.Count];
        var components = new List<List<int>>();
        for (int i = 0; i < nodes.Count; i++)
        {
            if (visited[i]) continue;
            var comp = new List<int>();
            var q = new Queue<int>();
            visited[i] = true;
            q.Enqueue(i);
            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                comp.Add(cur);
                foreach (int ei in adj[cur])
                {
                    var e = edges[ei];
                    int nxt = e.From == cur ? e.To : e.From;
                    if (!visited[nxt])
                    {
                        visited[nxt] = true;
                        q.Enqueue(nxt);
                    }
                }
            }
            components.Add(comp);
        }

        int stubCount = 0;
        var compOutfalls = new List<(List<int> Nodes, int OutfallIdx)>(components.Count);
        foreach (var comp in components)
        {
            var inDeg = new Dictionary<int, int>();
            var outDeg = new Dictionary<int, int>();
            foreach (int v in comp)
            {
                inDeg[v] = 0;
                outDeg[v] = 0;
            }
            var compSet = new HashSet<int>(comp);
            foreach (var e in edges)
            {
                if (!compSet.Contains(e.From)) continue;
                outDeg[e.From]++;
                inDeg[e.To]++;
            }

            var cleanSinks = comp.Where(v => outDeg[v] == 0 && inDeg[v] == 1).ToList();
            int outfallIdx;
            if (cleanSinks.Count > 0)
            {
                outfallIdx = has3DZ
                    ? cleanSinks.OrderBy(v => nodes[v].Z).ThenByDescending(v => v).First()
                    : cleanSinks.OrderByDescending(v => v).First();
                nodes[outfallIdx].IsOutfall = true;
            }
            else
            {
                var zeroOut = comp.Where(v => outDeg[v] == 0).ToList();
                int terminal = zeroOut.Count > 0
                    ? (has3DZ ? zeroOut.OrderBy(v => nodes[v].Z).ThenByDescending(v => v).First() : zeroOut.OrderByDescending(v => v).First())
                    : (has3DZ ? comp.OrderBy(v => nodes[v].Z).ThenByDescending(v => v).First() : comp.OrderByDescending(v => v).First());

                double ux = 1.0, uy = 0.0;
                int maxDiam = defaultDiam;
                foreach (var e in edges)
                {
                    if (e.To == terminal || e.From == terminal)
                    {
                        if (e.DiameterMm > maxDiam) maxDiam = e.DiameterMm;
                        int other = e.To == terminal ? e.From : e.To;
                        double dx = nodes[terminal].X - nodes[other].X;
                        double dy = nodes[terminal].Y - nodes[other].Y;
                        double len = Math.Sqrt(dx * dx + dy * dy);
                        if (len > 1e-4)
                        {
                            ux = dx / len;
                            uy = dy / len;
                        }
                    }
                }

                double stubLen = 5.0;
                outfallIdx = nodes.Count;
                nodes.Add(new NodeRec
                {
                    Index = outfallIdx,
                    X = nodes[terminal].X + ux * stubLen,
                    Y = nodes[terminal].Y + uy * stubLen,
                    Z = nodes[terminal].Z - stubLen * slope,
                    IsOutfall = true,
                });
                edges.Add(new EdgeRec
                {
                    From = terminal,
                    To = outfallIdx,
                    LengthM = stubLen,
                    DiameterMm = maxDiam,
                    RoughnessN = manningN,
                });
                comp.Add(outfallIdx);
                stubCount++;
            }

            compOutfalls.Add((comp, outfallIdx));
        }

        if (stubCount > 0)
            warnings.Add($"합류/순환 말단에 방류 연결관 {stubCount}개소 자동 부착");

        var adjFull = new List<int>[nodes.Count];
        for (int i = 0; i < nodes.Count; i++) adjFull[i] = new List<int>();
        for (int ei = 0; ei < edges.Count; ei++)
        {
            adjFull[edges[ei].From].Add(ei);
            adjFull[edges[ei].To].Add(ei);
        }

        foreach (var (comp, outfallIdx) in compOutfalls)
        {
            var compSet = new HashSet<int>(comp);
            if (!has3DZ)
            {
                var dist = new Dictionary<int, double>();
                var settled = new HashSet<int>();
                foreach (int v in comp) dist[v] = double.PositiveInfinity;
                dist[outfallIdx] = 0.0;

                while (settled.Count < comp.Count)
                {
                    int best = -1;
                    double bestD = double.PositiveInfinity;
                    foreach (int v in comp)
                    {
                        if (!settled.Contains(v) && dist[v] < bestD)
                        {
                            bestD = dist[v];
                            best = v;
                        }
                    }
                    if (best < 0) break;
                    settled.Add(best);

                    foreach (int ei in adjFull[best])
                    {
                        var e = edges[ei];
                        int nxt = e.From == best ? e.To : e.From;
                        if (!compSet.Contains(nxt)) continue;
                        double cand = bestD + e.LengthM;
                        if (cand < dist[nxt]) dist[nxt] = cand;
                    }
                }

                foreach (int v in comp)
                {
                    double d = IsFinite(dist[v]) ? dist[v] : 0.0;
                    nodes[v].InvertElev = Math.Round(baseElev + d * slope, 3);
                }

                foreach (var e in edges)
                {
                    if (!compSet.Contains(e.From)) continue;
                    bool shouldFlip = false;
                    if (e.From == outfallIdx) shouldFlip = true;
                    else if (e.To != outfallIdx && dist[e.From] < dist[e.To] - 1e-6) shouldFlip = true;
                    if (shouldFlip)
                    {
                        int tmp = e.From;
                        e.From = e.To;
                        e.To = tmp;
                    }
                }
            }
            else
            {
                foreach (int v in comp)
                    nodes[v].InvertElev = Math.Round(nodes[v].Z, 3);

                foreach (int ei in adjFull[outfallIdx])
                {
                    var e = edges[ei];
                    if (e.From == outfallIdx)
                    {
                        int tmp = e.From;
                        e.From = e.To;
                        e.To = tmp;
                    }
                    if (nodes[outfallIdx].InvertElev >= nodes[e.From].InvertElev)
                        nodes[outfallIdx].InvertElev = Math.Round(nodes[e.From].InvertElev - Math.Max(0.05, e.LengthM * slope), 3);
                }
            }
        }

        int jSeq = 0, oSeq = 0;
        for (int i = 0; i < nodes.Count; i++)
        {
            double maxDiamM = defaultDiam / 1000.0;
            foreach (int ei in adjFull[i])
            {
                double dm = edges[ei].DiameterMm / 1000.0;
                if (dm > maxDiamM) maxDiamM = dm;
            }
            nodes[i].MaxDepth = Math.Round(Math.Max(coverDepth, maxDiamM + 1.2), 3);
            nodes[i].Id = nodes[i].IsOutfall ? $"O{++oSeq}" : $"J{++jSeq}";
        }

        for (int ei = 0; ei < edges.Count; ei++)
            edges[ei].Id = $"C{ei + 1}";

        var inCounts = new int[nodes.Count];
        foreach (var e in edges) inCounts[e.To]++;

        var sourceJunctions = new List<int>();
        foreach (var (comp, _) in compOutfalls)
        {
            var roots = comp.Where(v => !nodes[v].IsOutfall && inCounts[v] == 0)
                            .OrderByDescending(v => nodes[v].InvertElev)
                            .ToList();
            if (roots.Count == 0)
            {
                var nonOutfalls = comp.Where(v => !nodes[v].IsOutfall)
                                      .OrderByDescending(v => nodes[v].InvertElev)
                                      .ToList();
                if (nonOutfalls.Count > 0) roots.Add(nonOutfalls[0]);
            }
            sourceJunctions.AddRange(roots);
        }

        sourceJunctions = sourceJunctions
            .Distinct()
            .OrderByDescending(v => nodes[v].InvertElev)
            .Take(8)
            .ToList();

        string inpText = EmitAsciiSwmmInp(nodes, edges, adjFull, sourceJunctions, manningN, rainPeak);

        try
        {
            new InpDocument(inpText).ValidateForRun();
        }
        catch (Exception ex)
        {
            return Fail("생성된 수리해석 입력 검증 실패: " + ex.Message);
        }

        string elevNote = has3DZ ? "3D 실표고" : $"2D 임시구배 {slope * 100.0:0.##}%";
        string summary = $"절점 {jSeq} · 방류구 {oSeq} · 관로 {edges.Count} ({elevNote})";
        return new CadToSwmmResult(
            Success: true,
            InpText: inpText,
            JunctionCount: jSeq,
            OutfallCount: oSeq,
            ConduitCount: edges.Count,
            UsedAssumedElevations: !has3DZ,
            Summary: summary,
            Warnings: warnings);
    }

    public static CadToSwmmResult BuildFromNetinpGraph(
        IReadOnlyList<NetinpNode>? nodes,
        IReadOnlyList<NetinpLink>? links,
        double defaultDiameterMm = 400.0,
        double defaultElevationM = 20.0,
        CadToSwmmOptions? options = null)
    {
        if (nodes == null || nodes.Count < 2 || links == null || links.Count == 0)
            return Fail("수리해석으로 연동하려면 노드 2개 이상과 관로 1개 이상이 필요합니다.");

        int fallbackDiam = ClampInt((int)Math.Round(defaultDiameterMm > 0 ? defaultDiameterMm : 400.0), 200, 5000);
        double baseElev = IsFinite(defaultElevationM) ? defaultElevationM : 20.0;
        CadToSwmmOptions baseOpt = options ?? new CadToSwmmOptions();
        CadToSwmmOptions mergedOpt = baseOpt with
        {
            DefaultDiameterMm = fallbackDiam,
            BaseOutfallElevationM = baseElev,
        };

        var byKey = new Dictionary<string, NetinpNode>(StringComparer.OrdinalIgnoreCase);
        var ptList = new List<CadHydraulicNodePoint>(nodes.Count);
        foreach (var n in nodes)
        {
            if (n?.Binding == null) continue;
            if (!string.IsNullOrWhiteSpace(n.Binding.RawExternalId) && !byKey.ContainsKey(n.Binding.RawExternalId))
                byKey[n.Binding.RawExternalId] = n;
            if (!string.IsNullOrWhiteSpace(n.Binding.Handle) && !byKey.ContainsKey(n.Binding.Handle))
                byKey[n.Binding.Handle] = n;
            ptList.Add(new CadHydraulicNodePoint(n.Binding.Handle, n.X, n.Y, n.Elevation, n.Binding.RawExternalId));
        }

        var polyLines = new List<CadHydraulicPolyline>(links.Count);
        foreach (var l in links)
        {
            if (l == null) continue;
            if (!byKey.TryGetValue(l.FromRawId ?? "", out var fn) || !byKey.TryGetValue(l.ToRawId ?? "", out var tn))
                continue;
            int diam = l.Diameter > 0 ? ClampInt((int)Math.Round(l.Diameter), 200, 5000) : fallbackDiam;
            polyLines.Add(new CadHydraulicPolyline(
                l.Binding?.Handle ?? "",
                new (double X, double Y, double Z)[] { (fn.X, fn.Y, fn.Elevation), (tn.X, tn.Y, tn.Elevation) },
                DiameterMm: diam));
        }

        if (polyLines.Count == 0)
            return Fail("선택된 링크의 양단 노드를 매칭할 수 없습니다. 노드(POINT)와 링크(폴리선)가 끝점에서 일치하는지 확인하세요.");

        return BuildFromCadPolylines(polyLines, ptList, mergedOpt);
    }

        public static string SaveInpFile(string inpText, string targetDirectory, string filePrefix = "cad_hydraulic")
    {
        if (string.IsNullOrWhiteSpace(inpText))
            throw new ArgumentException("저장할 INP 내용이 비어 있습니다.", nameof(inpText));
        string dir = string.IsNullOrWhiteSpace(targetDirectory)
            ? Path.Combine(Path.GetTempPath(), "ppiep", "hydraulic")
            : targetDirectory;
        Directory.CreateDirectory(dir);

        string safePrefix = new string((filePrefix ?? "cad_hydraulic")
            .Where(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
            .ToArray());
        if (safePrefix.Length == 0) safePrefix = "cad_hydraulic";

        string fileName = $"{safePrefix}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N").Substring(0, 4)}.inp";
        string fullPath = Path.Combine(dir, fileName);
        File.WriteAllText(fullPath, inpText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return fullPath;
    }

    private static string EmitAsciiSwmmInp(
        List<NodeRec> nodes,
        List<EdgeRec> edges,
        List<int>[] adjFull,
        List<int> sourceJunctions,
        double manningN,
        double rainPeakMmHr)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("[TITLE]");
        sb.AppendLine("PPiep CAD Hydraulic Network Model");
        sb.AppendLine();

        sb.AppendLine("[OPTIONS]");
        sb.AppendLine("FLOW_UNITS           CMS");
        sb.AppendLine("INFILTRATION         HORTON");
        sb.AppendLine("FLOW_ROUTING         DYNWAVE");
        sb.AppendLine("LINK_OFFSETS         DEPTH");
        sb.AppendLine("MIN_SLOPE            0");
        sb.AppendLine("START_DATE           07/01/2026");
        sb.AppendLine("START_TIME           00:00:00");
        sb.AppendLine("REPORT_START_DATE    07/01/2026");
        sb.AppendLine("REPORT_START_TIME    00:00:00");
        sb.AppendLine("END_DATE             07/01/2026");
        sb.AppendLine("END_TIME             02:00:00");
        sb.AppendLine("ROUTING_STEP         0:00:15");
        sb.AppendLine("REPORT_STEP          00:05:00");
        sb.AppendLine("WET_STEP             00:01:00");
        sb.AppendLine();

        sb.AppendLine("[RAINGAGES]");
        sb.AppendLine("RG1              INTENSITY 00:05   1.0      TIMESERIES TS_RAIN");
        sb.AppendLine();

        sb.AppendLine("[SUBCATCHMENTS]");
        var subIds = new List<string>(sourceJunctions.Count);
        for (int i = 0; i < sourceJunctions.Count; i++)
        {
            int jIdx = sourceJunctions[i];
            string sid = $"S{i + 1}";
            subIds.Add(sid);
            double diamM = 0.40;
            foreach (int ei in adjFull[jIdx])
            {
                double dm = edges[ei].DiameterMm / 1000.0;
                if (dm > diamM) diamM = dm;
            }
            double areaHa = Clamp(Math.Pow(diamM / 0.40, 2.0) * 1.2, 0.25, 3.0);
            double widthM = Math.Round(Math.Sqrt(areaHa * 10000.0) * 1.2, 1);
            sb.AppendFormat(CultureInfo.InvariantCulture,
                "{0,-16} {1,-16} {2,-16} {3:0.###}    65       {4:0.#}      0.5      0\n",
                sid, "RG1", nodes[jIdx].Id, areaHa, widthM);
        }
        sb.AppendLine();

        sb.AppendLine("[SUBAREAS]");
        foreach (string sid in subIds)
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0,-16} 0.015      0.10       1.5        5.0        25         OUTLET\n", sid);
        sb.AppendLine();

        sb.AppendLine("[INFILTRATION]");
        foreach (string sid in subIds)
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0,-16} 76.2       3.81       4.0        7          0\n", sid);
        sb.AppendLine();

        sb.AppendLine("[JUNCTIONS]");
        foreach (var n in nodes.Where(x => !x.IsOutfall))
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0,-16} {1,-10:0.###} {2,-10:0.###} 0          0          0\n", n.Id, n.InvertElev, n.MaxDepth);
        sb.AppendLine();

        sb.AppendLine("[OUTFALLS]");
        foreach (var n in nodes.Where(x => x.IsOutfall))
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0,-16} {1,-10:0.###} FREE       NO\n", n.Id, n.InvertElev);
        sb.AppendLine();

        sb.AppendLine("[CONDUITS]");
        foreach (var e in edges)
        {
            double edgeN = e.RoughnessN > 0.001 && e.RoughnessN < 0.2 ? e.RoughnessN : manningN;
            sb.AppendFormat(CultureInfo.InvariantCulture,
                "{0,-16} {1,-16} {2,-16} {3,-10:0.###} {4,-10:0.####} 0          0          0          0\n",
                e.Id, nodes[e.From].Id, nodes[e.To].Id, e.LengthM, edgeN);
        }
        sb.AppendLine();

        sb.AppendLine("[XSECTIONS]");
        foreach (var e in edges)
        {
            double dm = Math.Max(0.20, e.DiameterMm / 1000.0);
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0,-16} CIRCULAR     {1,-10:0.###} 0          0          0          1\n", e.Id, dm);
        }
        sb.AppendLine();

        sb.AppendLine("[TIMESERIES]");
        double[] factors =
        {
            0.35, 0.40, 0.45, 1.00, 1.00, 1.00, 1.00, 0.85, 0.30, 0.25, 0.20,
            0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0
        };
        var t0 = new DateTime(2026, 7, 1, 0, 0, 0);
        for (int i = 0; i < factors.Length; i++)
        {
            DateTime ts = t0.AddMinutes(i * 5);
            double val = Math.Round(rainPeakMmHr * factors[i], 2);
            sb.AppendFormat(CultureInfo.InvariantCulture, "TS_RAIN          {0:MM/dd/yyyy HH:mm}       {1:0.##}\n", ts, val);
        }
        sb.AppendLine();

        sb.AppendLine("[COORDINATES]");
        foreach (var n in nodes)
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0,-16} {1,-12:0.###} {2,-12:0.###}\n", n.Id, n.X, n.Y);
        sb.AppendLine();

        sb.AppendLine("[REPORT]");
        sb.AppendLine("SUBCATCHMENTS ALL");
        sb.AppendLine("NODES ALL");
        sb.AppendLine("LINKS ALL");
        return sb.ToString();
    }

    private static CadToSwmmResult Fail(string msg) =>
        new(false, "", 0, 0, 0, false, "", Array.Empty<string>(), msg);

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    private static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);
    private static int ClampInt(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
}
