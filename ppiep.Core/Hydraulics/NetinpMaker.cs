using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum NetinpIdMode { Handle, Xdata }
public enum NetinpNodeKind { Junction, Reservoir, Tank }
public enum NetinpLinkKind { Pipe, Pump, Valve }
public enum RoughnessLaw { HazenWilliams, DarcyWeisbach, ChezyManning }
public enum HydraulicUnits { LPS, GPM, MLD, CMH, CMD }
public enum NetinpBoundaryPolicy { BlockMissing, IncludeProvided }

public sealed record XdataGroup(string Namespace, string Group, IReadOnlyList<string> Values);

public sealed record NetinpNodeBinding(
    string RawExternalId, string Handle, string DrawingUuid, string Revision,
    IReadOnlyList<XdataGroup> Xdata);

public sealed record NetinpNode(
    NetinpNodeBinding Binding, NetinpNodeKind Kind, double Elevation,
    double X, double Y, double Demand, string DemandPattern, double Head,
    double InitLevel = 3.0, double MinLevel = 0.0, double MaxLevel = 5.0,
    double TankDiameter = 10.0, double MinVol = 0.0);

public sealed record NetinpLink(
    NetinpNodeBinding Binding, NetinpLinkKind Kind, string FromRawId, string ToRawId,
    double GeometricLength, double HydraulicLength, double Diameter, double Roughness,
    double MinorLoss, string ValveType, string Setting, string HeadCurve);

public sealed record PatternDef(string Id, IReadOnlyList<double> Multipliers);
public sealed record CurveDef(string Id, IReadOnlyList<(double X, double Y)> Points);

public sealed record NetinpMakerRequest(
    IReadOnlyList<NetinpNode> Nodes, IReadOnlyList<NetinpLink> Links,
    NetinpIdMode IdMode, string XdataNamespace, string XdataGroup,
    string DrawingUuid, string Revision, string TargetEngine, HydraulicUnits Units,
    RoughnessLaw Law, string Crs, NetinpBoundaryPolicy Boundary,
    IReadOnlyList<PatternDef> Patterns, IReadOnlyList<CurveDef> Curves,
    bool HasControlsOrRules, string InpPath, bool KmlIntent, string KmlPath, string SourceRevision);

public sealed record NetinpLoss(string Kind, string Detail);

public sealed record NetinpMakerResult(
    IReadOnlyList<string> Errors, IReadOnlyList<NetinpLoss> Losses,
    string Preview, string InpPath, string InpReceipt, string ManifestPath,
    string KmlPath, string KmlReceipt);

public static class NetinpMakerEngine
{
    private static string Fmt(double v) => v.ToString("0.########", CultureInfo.InvariantCulture);

    public static NetinpMakerResult Run(NetinpMakerRequest req)
    {
        req = req with
        {
            Nodes = req.Nodes ?? Array.Empty<NetinpNode>(),
            Links = req.Links ?? Array.Empty<NetinpLink>(),
            Patterns = req.Patterns ?? Array.Empty<PatternDef>(),
            Curves = req.Curves ?? Array.Empty<CurveDef>(),
        };
        var errors = new List<string>();
        var losses = new List<NetinpLoss>();
        NetinpMakerResult Fail(List<string> e) => new NetinpMakerResult(e, losses, "", "", "", "", "", "");

        if (req.Nodes.Count == 0) errors.Add("선택 노드 0건 — NOT_APPLIED.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SourceRevision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.DrawingUuid) || string.IsNullOrWhiteSpace(req.Revision))
            errors.Add("AMBIGUOUS_BINDING: drawing UUID/revision 범위 명시 필수.");
        if (req.TargetEngine != "epanet-2.2") errors.Add($"UNKNOWN_ENGINE: '{req.TargetEngine}' — 2.2만 지원(2.0 문법 미확정·거절).");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS 선언 필수(기록만·변환 경로 부재).");
        if (req.IdMode == NetinpIdMode.Xdata && (string.IsNullOrWhiteSpace(req.XdataNamespace) || string.IsNullOrWhiteSpace(req.XdataGroup)))
            errors.Add("AMBIGUOUS_BINDING: XDATA namespace/group 명시 필수.");
        if (req.HasControlsOrRules) errors.Add("OPAQUE_REFERENCE: controls/rules 존재 — opaque 텍스트 직렬화 경로 부재·거절.");
        if (string.IsNullOrWhiteSpace(req.InpPath)) errors.Add("INP 경로 명시 필수.");
        if (req.KmlIntent && string.IsNullOrWhiteSpace(req.KmlPath)) errors.Add("KML 선택 시 경로 명시 필수.");
        if (errors.Count > 0) return Fail(errors);

        string Resolve(NetinpNodeBinding b, string role)
        {
            string id;
            if (req.IdMode == NetinpIdMode.Handle)
            {
                if (b.DrawingUuid != req.DrawingUuid || b.Revision != req.Revision)
                { errors.Add($"AMBIGUOUS_BINDING: {role} handle 범위 불일치(UUID/revision)."); return ""; }
                id = b.Handle;
            }
            else
            {
                var vals = b.Xdata.Where(g => g.Namespace == req.XdataNamespace && g.Group == req.XdataGroup)
                    .SelectMany(g => g.Values).ToList();
                if (vals.Count != 1)
                { errors.Add($"AMBIGUOUS_BINDING: {role} XDATA cardinality={vals.Count}(1 필수·모호/미해결 거절)."); return ""; }
                id = vals[0];
            }
            if (string.IsNullOrWhiteSpace(id) || id.Length > 31 || id.Any(char.IsWhiteSpace))
            { errors.Add($"AMBIGUOUS_BINDING: {role} ID 문법 위반(공백/31자/빈 값)."); return ""; }
            return id;
        }
        var nodeIds = new List<string>();
        var rawToResolved = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in req.Nodes)
        {
            string id = Resolve(n.Binding, "node:" + n.Binding.RawExternalId);
            if (id.Length == 0) continue;
            if (nodeIds.Contains(id, StringComparer.OrdinalIgnoreCase))
            { errors.Add($"AMBIGUOUS_BINDING: 노드 ID 중복 '{id}'."); continue; }
            nodeIds.Add(id);
            rawToResolved[n.Binding.RawExternalId] = id;
        }
        var linkIds = new List<string>();
        foreach (var l in req.Links)
        {
            string id = Resolve(l.Binding, "link:" + l.Binding.RawExternalId);
            if (id.Length == 0) continue;
            if (linkIds.Contains(id, StringComparer.OrdinalIgnoreCase))
            { errors.Add($"AMBIGUOUS_BINDING: 링크 ID 중복 '{id}'."); continue; }
            linkIds.Add(id);
        }
        if (errors.Count > 0) return Fail(errors);

        var patById = req.Patterns.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var curveById = req.Curves.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var referencedPats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedCurves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var linkRows = new List<(NetinpLink L, string Id, string A, string B)>();
        int li = 0;
        foreach (var l in req.Links)
        {
            string id = linkIds[li++];
            if (!rawToResolved.TryGetValue(l.FromRawId, out string a) || !rawToResolved.TryGetValue(l.ToRawId, out string b))
            { errors.Add($"DANGLING_REF: link {id} 단점 '{l.FromRawId}'/'{l.ToRawId}' 선택 노드 부재(묵시 drop 금지·차단)."); continue; }
            if (l.Kind == NetinpLinkKind.Pipe)
            {
                if (l.HydraulicLength <= 0 || l.Diameter <= 0 || l.Roughness <= 0 || l.MinorLoss < 0)
                { errors.Add($"INVALID_UNIT: pipe {id} 수리 길이/직경/조도 양수 및 국부손실 0 이상 필수(역할별 검증)."); continue; }
                if (Math.Abs(l.GeometricLength - l.HydraulicLength) > 1e-9)
                    losses.Add(new NetinpLoss("GEOMETRY_LENGTH_DIFFERS", $"link {id}: 기하 {Fmt(l.GeometricLength)} ≠ 수리 {Fmt(l.HydraulicLength)} — 수리 길이 직렬화(분리 원문)."));
            }
            else if (l.Kind == NetinpLinkKind.Pump)
            {
                if (!string.IsNullOrWhiteSpace(l.HeadCurve))
                {
                    referencedCurves.Add(l.HeadCurve);
                    if (!curveById.ContainsKey(l.HeadCurve))
                    { errors.Add($"DANGLING_REF: pump {id} HEAD curve '{l.HeadCurve}' 부재."); continue; }
                }
                else if (string.IsNullOrWhiteSpace(l.Setting))
                {
                    errors.Add($"INVALID_UNIT: pump {id} HEAD curve 또는 POWER setting 필수."); continue;
                }
            }
            else if (l.Kind == NetinpLinkKind.Valve)
            {
                if (l.Diameter <= 0 || l.MinorLoss < 0 || string.IsNullOrWhiteSpace(l.ValveType) || string.IsNullOrWhiteSpace(l.Setting))
                { errors.Add($"INVALID_UNIT: valve {id} 직경/유형/setting/국부손실 확인 필수."); continue; }
                if (string.Equals(l.ValveType.Trim(), "GPV", StringComparison.OrdinalIgnoreCase))
                {
                    referencedCurves.Add(l.Setting);
                    if (!curveById.ContainsKey(l.Setting))
                    { errors.Add($"DANGLING_REF: GPV valve {id} curve '{l.Setting}' 부재."); continue; }
                }
            }
            linkRows.Add((l, id, a, b));
        }
        foreach (var n in req.Nodes)
        {
            if (!string.IsNullOrWhiteSpace(n.DemandPattern))
            {
                referencedPats.Add(n.DemandPattern);
                if (!patById.ContainsKey(n.DemandPattern)) errors.Add($"DANGLING_REF: node demand pattern '{n.DemandPattern}' 부재.");
            }
        }
        if (errors.Count > 0) return Fail(errors);
        foreach (var p in req.Patterns.Where(p => !referencedPats.Contains(p.Id)))
        {
            if (req.Boundary == NetinpBoundaryPolicy.IncludeProvided)
                losses.Add(new NetinpLoss("DEPENDENCY_INCLUDED", $"pattern {p.Id} 미참조·명시 포함(IncludeProvided)."));
            else
                losses.Add(new NetinpLoss("DEPENDENCY_EXCLUDED", $"pattern {p.Id} 미참조·명시 제외(BlockMissing·묵시 아님)."));
        }
        foreach (var c in req.Curves.Where(c => !referencedCurves.Contains(c.Id)))
        {
            if (req.Boundary == NetinpBoundaryPolicy.IncludeProvided)
                losses.Add(new NetinpLoss("DEPENDENCY_INCLUDED", $"curve {c.Id} 미참조·명시 포함."));
            else
                losses.Add(new NetinpLoss("DEPENDENCY_EXCLUDED", $"curve {c.Id} 미참조·명시 제외."));
        }
        losses.Add(new NetinpLoss("RESIDUAL_REFERENCE_RISK", "controls/rules 부재 가정(존재 시 OPAQUE_REFERENCE 거절)·필수 섹션 외 잔여 참조 위험 기록."));

        string lawToken = req.Law switch { RoughnessLaw.HazenWilliams => "H-W", RoughnessLaw.DarcyWeisbach => "D-W", _ => "C-M" };
        var sb = new StringBuilder();
        sb.Append("[TITLE]\nNetinpMaker — ").Append(req.SourceRevision).Append('\n');
        var junc = req.Nodes.Where(n => n.Kind == NetinpNodeKind.Junction).ToList();
        var resv = req.Nodes.Where(n => n.Kind == NetinpNodeKind.Reservoir).ToList();
        var tank = req.Nodes.Where(n => n.Kind == NetinpNodeKind.Tank).ToList();
        string NodeId(NetinpNode n) => rawToResolved[n.Binding.RawExternalId];
        if (junc.Count > 0)
        {
            sb.Append("[JUNCTIONS]\n");
            foreach (var n in junc)
                sb.Append(NodeId(n)).Append(' ').Append(Fmt(n.Elevation)).Append(' ').Append(Fmt(n.Demand))
                  .Append(string.IsNullOrWhiteSpace(n.DemandPattern) ? "" : " " + n.DemandPattern).Append('\n');
        }
        if (resv.Count > 0)
        {
            sb.Append("[RESERVOIRS]\n");
            foreach (var n in resv) sb.Append(NodeId(n)).Append(' ').Append(Fmt(n.Head)).Append('\n');
        }
        if (tank.Count > 0)
        {
            foreach (var n in tank)
            {
                if (n.TankDiameter <= 0 || n.MinLevel < 0 || n.MaxLevel <= n.MinLevel || n.InitLevel < n.MinLevel || n.InitLevel > n.MaxLevel)
                    return Fail(new List<string> { $"INVALID_UNIT: tank {NodeId(n)} 수위/직경 범위(Min<=Init<=Max, Diam>0) 확인 필수." });
            }
            sb.Append("[TANKS]\n");
            foreach (var n in tank)
                sb.Append(NodeId(n)).Append(' ').Append(Fmt(n.Elevation)).Append(' ').Append(Fmt(n.InitLevel))
                  .Append(' ').Append(Fmt(n.MinLevel)).Append(' ').Append(Fmt(n.MaxLevel)).Append(' ').Append(Fmt(n.TankDiameter))
                  .Append(' ').Append(Fmt(n.MinVol)).Append('\n');
        }
        foreach (var kind in new[] { NetinpLinkKind.Pipe, NetinpLinkKind.Pump, NetinpLinkKind.Valve })
        {
            var rows = linkRows.Where(r => r.L.Kind == kind).ToList();
            if (rows.Count == 0) continue;
            sb.Append('[').Append(kind == NetinpLinkKind.Pipe ? "PIPES" : kind == NetinpLinkKind.Pump ? "PUMPS" : "VALVES").Append("]\n");
            foreach (var r in rows)
            {
                if (kind == NetinpLinkKind.Pipe)
                    sb.Append(r.Id).Append(' ').Append(r.A).Append(' ').Append(r.B).Append(' ').Append(Fmt(r.L.HydraulicLength))
                      .Append(' ').Append(Fmt(r.L.Diameter)).Append(' ').Append(Fmt(r.L.Roughness)).Append(' ').Append(Fmt(r.L.MinorLoss)).Append(" Open\n");
                else if (kind == NetinpLinkKind.Pump)
                    sb.Append(r.Id).Append(' ').Append(r.A).Append(' ').Append(r.B)
                      .Append(!string.IsNullOrWhiteSpace(r.L.HeadCurve) ? " HEAD " + r.L.HeadCurve : " POWER " + r.L.Setting).Append('\n');
                else
                    sb.Append(r.Id).Append(' ').Append(r.A).Append(' ').Append(r.B).Append(' ').Append(Fmt(r.L.Diameter))
                      .Append(' ').Append(r.L.ValveType).Append(' ').Append(r.L.Setting).Append(' ').Append(Fmt(r.L.MinorLoss)).Append('\n');
            }
        }
        var incPats = req.Patterns.Where(p => referencedPats.Contains(p.Id) || req.Boundary == NetinpBoundaryPolicy.IncludeProvided).ToList();
        if (incPats.Count > 0)
        {
            sb.Append("[PATTERNS]\n");
            foreach (var p in incPats)
                foreach (var m in p.Multipliers) sb.Append(p.Id).Append(' ').Append(Fmt(m)).Append('\n');
        }
        var incCurves = req.Curves.Where(c => referencedCurves.Contains(c.Id) || req.Boundary == NetinpBoundaryPolicy.IncludeProvided).ToList();
        if (incCurves.Count > 0)
        {
            sb.Append("[CURVES]\n");
            foreach (var c in incCurves)
                foreach (var pt in c.Points) sb.Append(c.Id).Append(' ').Append(Fmt(pt.X)).Append(' ').Append(Fmt(pt.Y)).Append('\n');
        }
        sb.Append("[OPTIONS]\nUNITS ").Append(req.Units).Append("\nHEADLOSS ").Append(lawToken).Append('\n');
        sb.Append("[COORDINATES]\n");
        foreach (var n in req.Nodes) sb.Append(NodeId(n)).Append(' ').Append(Fmt(n.X)).Append(' ').Append(Fmt(n.Y)).Append('\n');
        sb.Append("[END]\n");
        byte[] candidate = Encoding.UTF8.GetBytes(sb.ToString());
        string preview = $"노드 {req.Nodes.Count} · 링크 {linkRows.Count} · engine={req.TargetEngine} units={req.Units} law={lawToken} mode={req.IdMode}";

        var (backNodes, backLinks, backErrors) = Epanet2KmlEngine.Parse(candidate, "epanet-inp-2.x");
        if (backErrors.Count > 0)
            return Fail(new List<string> { "PARTIAL_PUBLICATION: 재파싱 오류 — 게시 중단(staging 보존)." });
        var expectedNodes = req.Nodes.Select(NodeId).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var actualNodes = backNodes.Select(n => n.Id).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var expectedLinks = linkRows.Select(r => r.Id).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var actualLinks = backLinks.Select(l => l.Id).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        if (!expectedNodes.SequenceEqual(actualNodes, StringComparer.OrdinalIgnoreCase) ||
            !expectedLinks.SequenceEqual(actualLinks, StringComparer.OrdinalIgnoreCase))
            return Fail(new List<string> { "PARTIAL_PUBLICATION: 재파싱 graph identity 불일치 — 게시 중단(staging 보존)." });
        foreach (var r in linkRows)
        {
            var bl = backLinks.First(l => string.Equals(l.Id, r.Id, StringComparison.OrdinalIgnoreCase));
            if (!string.Equals(bl.From, r.A, StringComparison.OrdinalIgnoreCase) || !string.Equals(bl.To, r.B, StringComparison.OrdinalIgnoreCase))
                return Fail(new List<string> { $"PARTIAL_PUBLICATION: link {r.Id} 단점 참조 불일치 — 게시 중단." });
        }

        if (File.Exists(req.InpPath))
            return Fail(new List<string> { "PARTIAL_PUBLICATION 방지: 기존 INP 대상 존재 — 새 경로만(기존 대상 보존)." });
        string inpHash = SwmmSnapshotParser.Sha256Hex(candidate);
        File.WriteAllBytes(req.InpPath, candidate);
        if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(req.InpPath)) != inpHash)
            return new NetinpMakerResult(new[] { "PARTIAL_PUBLICATION: INP readback 해시 불일치 — 부분 효과 보존." }, losses, preview, "", "", "", "", "");
        string manifestPath = req.InpPath + ".manifest.txt";
        var mb = new StringBuilder();
        mb.Append("#NetinpMaker loss manifest — raw ID 계보·길이 분리·잔여 위험\n");
        mb.Append("revision=").Append(req.SourceRevision).Append(" drawingUuid=").Append(req.DrawingUuid).Append(" mode=").Append(req.IdMode).Append('\n');
        mb.Append("engine=").Append(req.TargetEngine).Append(" units=").Append(req.Units).Append(" law=").Append(lawToken).Append(" crs=").Append(req.Crs).Append('\n');
        foreach (var n in req.Nodes) mb.Append("node|").Append(n.Binding.RawExternalId).Append("→").Append(NodeId(n)).Append('\n');
        foreach (var r in linkRows) mb.Append("link|").Append(r.L.Binding.RawExternalId).Append("→").Append(r.Id).Append("|geom=").Append(Fmt(r.L.GeometricLength)).Append("|hyd=").Append(Fmt(r.L.HydraulicLength)).Append('\n');
        foreach (var l in losses) mb.Append("loss|").Append(l.Kind).Append('|').Append(l.Detail).Append('\n');
        File.WriteAllText(manifestPath, mb.ToString(), new UTF8Encoding(false));
        string inpReceipt = $"INP PUBLISH VERIFIED nodes={req.Nodes.Count} links={linkRows.Count} 재파싱일치 readback해시일치 CAD/XData불변";

        string kmlPathOut = "", kmlReceipt = "";
        if (req.KmlIntent)
        {
            if (File.Exists(req.KmlPath))
            {
                errors.Add("PARTIAL_PUBLICATION: KML 대상 존재 — INP 보존·KML 미게시(별도 상태·기존 보존).");
                return new NetinpMakerResult(errors, losses, preview, req.InpPath, inpReceipt, manifestPath, "", "KML_NOT_PUBLISHED collision");
            }
            var kreq = new Epanet2KmlRequest(candidate, inpHash, "epanet-inp-2.x", req.Crs,
                GeodeticAxisOrder.LonLat, EpanetAltitudePolicy.Omit, "", req.SourceRevision,
                Epanet2KmlMode.Publish, req.KmlPath, null, ViewerPolicy.None, "");
            var kr = Epanet2KmlEngine.Run(kreq);
            if (kr.Errors.Count > 0)
            {
                errors.Add("PARTIAL_PUBLICATION: KML 실패 — INP 보존(자동 rollback 금지): " + string.Join("; ", kr.Errors));
                return new NetinpMakerResult(errors, losses, preview, req.InpPath, inpReceipt, manifestPath, "", "KML_FAILED " + string.Join("; ", kr.Errors));
            }
            kmlPathOut = kr.MainPath;
            kmlReceipt = "KML " + kr.MainReceipt + " (별도 receipt·G-308 재사용)";
        }
        else kmlReceipt = "KML_NOT_REQUESTED";
        return new NetinpMakerResult(Array.Empty<string>(), losses, preview, req.InpPath, inpReceipt, manifestPath, kmlPathOut, kmlReceipt);
    }
}