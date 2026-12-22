using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum NetMergeMode { DisjointUnion, ExplicitConnect }
public enum MergeCollisionPolicy { RejectAll, DeterministicRename }
public enum GlobalOptionPolicy { RejectAll, AdoptFirstSource }
public enum NetMergeOperation { Draft, Publish }

public sealed record InpSnapshot(string SourceId, string Hash, string Profile, byte[] Bytes);

public sealed record ConnectMapping(
    int SourceA, string NodeA, int SourceB, string NodeB,
    string TargetId, string Kind, string Head, string Demand, string Datum);

public sealed record NetMergeRequest(
    IReadOnlyList<InpSnapshot> Sources, string TargetProfile, NetMergeMode Mode,
    MergeCollisionPolicy Collision, GlobalOptionPolicy Options,
    IReadOnlyList<ConnectMapping> Connects, string SourceRevision,
    NetMergeOperation Operation, string TargetPath);

public sealed record ComponentReport(int Index, int Nodes, int Links, int Supplies, int Isolated, int ParallelPipes);
public sealed record NetMergeLoss(string Kind, string Detail);

public sealed record NetMergeResult(
    IReadOnlyList<string> Errors, IReadOnlyList<NetMergeLoss> Losses,
    IReadOnlyList<string> ConflictTable, IReadOnlyList<string> RemapPlan,
    IReadOnlyList<ComponentReport> Components, string Preview,
    string CandidatePath, string ReceiptPath, string Receipt);

public static class NetMergeEngine
{
    private static readonly string[] NodeSecs = { "JUNCTIONS", "RESERVOIRS", "TANKS" };
    private static readonly string[] LinkSecs = { "PIPES", "PUMPS", "VALVES" };
    private static readonly string[] NodeAux = { "COORDINATES", "DEMANDS", "SOURCES", "QUALITY", "MIXING" };
    private static readonly string[] LinkAux = { "VERTICES", "STATUS", "ENERGY" };
    private static readonly string[] GlobalSecs = { "OPTIONS", "TIMES", "REPORT" };
    private static readonly string[] OpaqueSecs = { "CONTROLS", "RULES", "LABELS", "SYMBOLS", "BACKDROP", "REACTIONS" };
    private static readonly StringComparer IdCmp = StringComparer.OrdinalIgnoreCase;

    private static List<(string Name, List<string[]> Lines)> ParseSections(byte[] bytes)
    {
        var result = new List<(string, List<string[]>)>();
        var current = new List<string[]>();
        string name = "";
        foreach (string raw in Encoding.UTF8.GetString(bytes).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            string line = raw.Trim();
            int semi = line.IndexOf(';');
            if (semi >= 0) line = line.Substring(0, semi).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("["))
            {
                if (name.Length > 0) result.Add((name, current));
                int close = line.IndexOf(']');
                name = close > 1 ? line.Substring(1, close - 1).ToUpperInvariant() : "";
                current = new List<string[]>();
                continue;
            }
            var tok = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tok.Length > 0) current.Add(tok);
        }
        if (name.Length > 0) result.Add((name, current));
        return result;
    }

    private static bool ValidId(string id) => id.Length > 0 && id.Length <= 31 && !id.Any(char.IsWhiteSpace);

    public static NetMergeResult Run(NetMergeRequest req)
    {
        req = req with
        {
            Sources = req.Sources ?? Array.Empty<InpSnapshot>(),
            Connects = req.Connects ?? Array.Empty<ConnectMapping>(),
        };
        var errors = new List<string>();
        var losses = new List<NetMergeLoss>();
        var conflicts = new List<string>();
        var remapPlan = new List<string>();
        var noComp = new List<ComponentReport>();
        NetMergeResult Fail(List<string> e) => new NetMergeResult(e, losses, conflicts, remapPlan, noComp, "", "", "", "");

        if (req.Sources.Count < 2) errors.Add("병합 입력 2개 이상 필수.");
        if (req.TargetProfile != "epanet-inp-2.x") errors.Add($"UNSUPPORTED_TARGET: profile '{req.TargetProfile}' 미지원.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SourceRevision 명시 필수(STALE).");
        if (req.Operation == NetMergeOperation.Publish && string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("후보 INP 새 경로 명시 필수.");
        if (errors.Count > 0) return Fail(errors);

        var parsed = new List<List<(string Name, List<string[]> Lines)>>();
        for (int i = 0; i < req.Sources.Count; i++)
        {
            var s = req.Sources[i];
            if (s.Bytes == null || s.Bytes.Length == 0) { errors.Add($"소스 {i} 빈 바이트."); continue; }
            if (!string.Equals(SwmmSnapshotParser.Sha256Hex(s.Bytes), s.Hash, StringComparison.OrdinalIgnoreCase))
                errors.Add($"STALE: 소스 {i} ({s.SourceId}) 해시 불일치 — 동결 위반.");
            if (s.Profile != "epanet-inp-2.x") errors.Add($"UNSUPPORTED_TARGET: 소스 {i} profile '{s.Profile}'.");
            parsed.Add(ParseSections(s.Bytes));
        }
        if (errors.Count > 0) return Fail(errors);
        losses.Add(new NetMergeLoss("COMMENT_STRIPPED", "주석 제거 파싱(typed rewrite 대상·원문은 소스 동결 보존)."));

        var nodeIds = new List<Dictionary<string, string>>();
        var linkIds = new List<Dictionary<string, string>>();
        var patternIds = new List<HashSet<string>>();
        var curveIds = new List<HashSet<string>>();
        var nodeKind = new List<Dictionary<string, string>>();
        foreach (var secs in parsed)
        {
            var ni = new Dictionary<string, string>(IdCmp);
            var li = new Dictionary<string, string>(IdCmp);
            var pi = new HashSet<string>(IdCmp);
            var ci = new HashSet<string>(IdCmp);
            var nk = new Dictionary<string, string>(IdCmp);
            foreach (var (name, lines) in secs)
            {
                if (OpaqueSecs.Contains(name) && lines.Count > 0)
                    errors.Add($"OPAQUE_REFERENCE: [{name}] 비어있지 않음 — 미지 텍스트 참조 rewrite 금지·거절.");
                if (NodeSecs.Contains(name))
                    foreach (var t in lines) { ni[t[0]] = t[0]; nk[t[0]] = name; }
                else if (LinkSecs.Contains(name))
                    foreach (var t in lines) li[t[0]] = t[0];
                else if (name == "PATTERNS")
                    foreach (var t in lines) pi.Add(t[0]);
                else if (name == "CURVES")
                    foreach (var t in lines) ci.Add(t[0]);
            }
            nodeIds.Add(ni); linkIds.Add(li); patternIds.Add(pi); curveIds.Add(ci); nodeKind.Add(nk);
        }
        if (errors.Count > 0) return Fail(errors);

        var seenNode = new Dictionary<string, int>(IdCmp);
        var seenLink = new Dictionary<string, int>(IdCmp);
        var seenPat = new Dictionary<string, int>(IdCmp);
        var seenCurve = new Dictionary<string, int>(IdCmp);
        for (int i = 0; i < parsed.Count; i++)
        {
            foreach (var id in nodeIds[i].Keys)
            {
                if (seenNode.TryGetValue(id, out int prev)) conflicts.Add($"ID_COLLISION|node|{id}|source{prev}|source{i}");
                else seenNode[id] = i;
            }
            foreach (var id in linkIds[i].Keys)
            {
                if (seenLink.TryGetValue(id, out int prev)) conflicts.Add($"ID_COLLISION|link|{id}|source{prev}|source{i}");
                else seenLink[id] = i;
            }
            foreach (var id in patternIds[i])
            {
                if (seenPat.TryGetValue(id, out int prev)) conflicts.Add($"ID_COLLISION|pattern|{id}|source{prev}|source{i}");
                else seenPat[id] = i;
            }
            foreach (var id in curveIds[i])
            {
                if (seenCurve.TryGetValue(id, out int prev)) conflicts.Add($"ID_COLLISION|curve|{id}|source{prev}|source{i}");
                else seenCurve[id] = i;
            }
        }
        string GlobalKey(int i, string sec)
        {
            var s = parsed[i].FirstOrDefault(x => x.Name == sec);
            return s.Lines == null ? "" : string.Join("\n", s.Lines.Select(l => string.Join(" ", l)));
        }
        var globalAdopt = new Dictionary<string, string>();
        foreach (string sec in GlobalSecs)
        {
            string first = GlobalKey(0, sec);
            bool differ = false;
            for (int i = 1; i < parsed.Count; i++)
                if (GlobalKey(i, sec) != first) { differ = true; conflicts.Add($"GLOBAL_OPTION_CONFLICT|{sec}|source0|source{i}"); }
            if (differ)
            {
                if (req.Options == GlobalOptionPolicy.RejectAll)
                    errors.Add($"GLOBAL_OPTION_CONFLICT: [{sec}] 상이 — 명시 채택 정책 필수(RejectAll).");
                else
                {
                    losses.Add(new NetMergeLoss("GLOBAL_OPTION_ADOPTED", $"[{sec}] source0 명시 채택(나머지 상이 값 폐기·원장)."));
                    globalAdopt[sec] = first;
                }
            }
            else globalAdopt[sec] = first;
        }
        if (errors.Count > 0) return Fail(errors);

        var remapNode = new List<Dictionary<string, string>>();
        var remapLink = new List<Dictionary<string, string>>();
        var remapPat = new List<Dictionary<string, string>>();
        var remapCurve = new List<Dictionary<string, string>>();
        var usedNode = new HashSet<string>(IdCmp);
        var usedLink = new HashSet<string>(IdCmp);
        var usedPat = new HashSet<string>(IdCmp);
        var usedCurve = new HashSet<string>(IdCmp);
        string Rename(string id, int src, HashSet<string> used)
        {
            string cand = $"S{src}_{id}";
            int n = 2;
            while (used.Contains(cand) || !ValidId(cand)) { cand = $"S{src}_{id}_{n}"; n++; if (n > 999) break; }
            return cand;
        }
        for (int i = 0; i < parsed.Count; i++)
        {
            var rn = new Dictionary<string, string>(IdCmp);
            foreach (var id in nodeIds[i].Values)
            {
                if (usedNode.Contains(id))
                {
                    if (req.Collision == MergeCollisionPolicy.RejectAll) { errors.Add($"ID_COLLISION: node '{id}' (source{i}) — 거절."); rn[id] = id; }
                    else { string nw = Rename(id, i, usedNode); rn[id] = nw; remapPlan.Add($"node|source{i}|{id}→{nw}"); usedNode.Add(nw); }
                }
                else { rn[id] = id; usedNode.Add(id); }
            }
            var rl = new Dictionary<string, string>(IdCmp);
            foreach (var id in linkIds[i].Values)
            {
                if (usedLink.Contains(id))
                {
                    if (req.Collision == MergeCollisionPolicy.RejectAll) { errors.Add($"ID_COLLISION: link '{id}' (source{i}) — 거절."); rl[id] = id; }
                    else { string nw = Rename(id, i, usedLink); rl[id] = nw; remapPlan.Add($"link|source{i}|{id}→{nw}"); usedLink.Add(nw); }
                }
                else { rl[id] = id; usedLink.Add(id); }
            }
            var rp = new Dictionary<string, string>(IdCmp);
            foreach (var id in patternIds[i])
            {
                if (usedPat.Contains(id))
                {
                    if (req.Collision == MergeCollisionPolicy.RejectAll) { errors.Add($"ID_COLLISION: pattern '{id}' (source{i}) — 거절."); rp[id] = id; }
                    else { string nw = Rename(id, i, usedPat); rp[id] = nw; remapPlan.Add($"pattern|source{i}|{id}→{nw}"); usedPat.Add(nw); }
                }
                else { rp[id] = id; usedPat.Add(id); }
            }
            var rc = new Dictionary<string, string>(IdCmp);
            foreach (var id in curveIds[i])
            {
                if (usedCurve.Contains(id))
                {
                    if (req.Collision == MergeCollisionPolicy.RejectAll) { errors.Add($"ID_COLLISION: curve '{id}' (source{i}) — 거절."); rc[id] = id; }
                    else { string nw = Rename(id, i, usedCurve); rc[id] = nw; remapPlan.Add($"curve|source{i}|{id}→{nw}"); usedCurve.Add(nw); }
                }
                else { rc[id] = id; usedCurve.Add(id); }
            }
            remapNode.Add(rn); remapLink.Add(rl); remapPat.Add(rp); remapCurve.Add(rc);
        }
        if (errors.Count > 0) return Fail(errors);
        foreach (var id in usedNode.Concat(usedLink).Concat(usedPat).Concat(usedCurve))
            if (!ValidId(id)) errors.Add($"UNSUPPORTED_TARGET: ID '{id}' 문법 위반(공백/31자).");
        if (errors.Count > 0) return Fail(errors);

        var weld = new Dictionary<string, string>(IdCmp);
        var weldRemove = new HashSet<string>(IdCmp);
        var weldReplace = new Dictionary<string, string[]>(IdCmp);
        if (req.Mode == NetMergeMode.ExplicitConnect)
        {
            if (req.Connects.Count == 0) errors.Add("NO_BOUNDARY_COMPONENT: EXPLICIT_CONNECT 매핑 0건 — 경계 성분 부재.");
            foreach (var c in req.Connects)
            {
                if (c.SourceA < 0 || c.SourceA >= parsed.Count || c.SourceB < 0 || c.SourceB >= parsed.Count)
                { errors.Add("UNRESOLVED_CONNECT_POLICY: 매핑 소스 인덱스 범위 밖."); continue; }
                if (string.IsNullOrWhiteSpace(c.TargetId) || string.IsNullOrWhiteSpace(c.Kind) ||
                    string.IsNullOrWhiteSpace(c.Head) || string.IsNullOrWhiteSpace(c.Demand) || string.IsNullOrWhiteSpace(c.Datum))
                { errors.Add("UNRESOLVED_CONNECT_POLICY: 병합 종류/수두/수요/기준면 명시 필수."); continue; }
                if (!ValidId(c.TargetId)) { errors.Add($"UNSUPPORTED_TARGET: 병합 ID '{c.TargetId}' 문법 위반."); continue; }
                if (!remapNode[c.SourceA].TryGetValue(c.NodeA, out string ra) || !remapNode[c.SourceB].TryGetValue(c.NodeB, out string rb))
                { errors.Add($"DANGLING_REF: 연결 노드 '{c.NodeA}'/'{c.NodeB}' 부재."); continue; }
                string ka = nodeKind[c.SourceA][c.NodeA]; string kb = nodeKind[c.SourceB][c.NodeB];
                string kindUp = c.Kind.ToUpperInvariant();
                if (kindUp != "JUNCTIONS" && kindUp != "RESERVOIRS" && kindUp != "TANKS")
                { errors.Add($"INCOMPATIBLE_NODE_KIND: '{c.Kind}' 유효 종류 아님."); continue; }
                if (ka != kb)
                    losses.Add(new NetMergeLoss("KIND_OVERRIDE", $"{ra}({ka})+{rb}({kb})→{kindUp} 명시(수두/수요 의미 변경·해석 타당성 별도)."));
                weld[ra] = c.TargetId;
                weld[rb] = c.TargetId;
                weldRemove.Add(ra); weldRemove.Add(rb);
                weldReplace[c.TargetId] = new[] { c.TargetId, c.Head, c.Demand };
                remapPlan.Add($"connect|{ra}+{rb}→{c.TargetId}({kindUp} head={c.Head} demand={c.Demand} datum={c.Datum})");
            }
            if (errors.Count > 0) return Fail(errors);
        }

        string MapNode(int i, string id)
        {
            if (!remapNode[i].TryGetValue(id, out string r)) return "";
            return weld.TryGetValue(r, out string w) ? w : r;
        }
        var mergedNodes = new Dictionary<string, List<string[]>>();
        foreach (string k in NodeSecs) mergedNodes[k] = new List<string[]>();
        var mergedLinks = new Dictionary<string, List<string[]>>();
        foreach (string k in LinkSecs) mergedLinks[k] = new List<string[]>();
        var mergedPat = new List<string[]>();
        var mergedCurve = new List<string[]>();
        var auxOut = new Dictionary<string, List<string[]>>();
        foreach (string s in NodeAux.Concat(LinkAux).Concat(new[] { "TAGS" })) auxOut[s] = new List<string[]>();
        var mergedNodeIds = new HashSet<string>(IdCmp);
        var mergedNodeKind = new Dictionary<string, string>(IdCmp);
        var linkEndpoints = new List<(string A, string B)>();

        for (int i = 0; i < parsed.Count; i++)
        {
            foreach (var (name, lines) in parsed[i])
            {
                if (GlobalSecs.Contains(name) || name == "TITLE" || OpaqueSecs.Contains(name)) continue;
                foreach (var t in lines)
                {
                    if (NodeSecs.Contains(name))
                    {
                        string nid = MapNode(i, t[0]);
                        if (nid.Length == 0) { errors.Add($"DANGLING_REF: node {t[0]} remap 부재."); continue; }
                        if (weldRemove.Contains(remapNode[i][t[0]])) continue;
                        var nt = (string[])t.Clone();
                        nt[0] = nid;
                        if (name == "JUNCTIONS" && nt.Length >= 4 && nt[3].Length > 0)
                        {
                            if (!remapPat[i].TryGetValue(nt[3], out string pr)) { errors.Add($"DANGLING_REF: demand pattern '{nt[3]}' 부재."); continue; }
                            nt[3] = pr;
                        }
                        mergedNodes[name].Add(nt);
                        mergedNodeIds.Add(nid); mergedNodeKind[nid] = name;
                    }
                    else if (LinkSecs.Contains(name))
                    {
                        if (t.Length < 3) { errors.Add($"DANGLING_REF: [{name}] {t[0]} 양단점 토큰 부족."); continue; }
                        string lid = remapLink[i][t[0]];
                        string a = MapNode(i, t[1]); string b = MapNode(i, t[2]);
                        if (a.Length == 0 || b.Length == 0) { errors.Add($"DANGLING_REF: link {t[0]} 단점 '{t[1]}'/'{t[2]}' 노드 부재."); continue; }
                        var nt = (string[])t.Clone();
                        nt[0] = lid; nt[1] = a; nt[2] = b;
                        if (name == "PUMPS")
                        {
                            for (int k = 3; k < nt.Length - 1; k++)
                            {
                                if (nt[k].Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (!remapCurve[i].TryGetValue(nt[k + 1], out string cr)) { errors.Add($"DANGLING_REF: pump HEAD curve '{nt[k + 1]}' 부재."); break; }
                                    nt[k + 1] = cr;
                                }
                                else if (nt[k].Equals("PATTERN", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (!remapPat[i].TryGetValue(nt[k + 1], out string pr)) { errors.Add($"DANGLING_REF: pump PATTERN '{nt[k + 1]}' 부재."); break; }
                                    nt[k + 1] = pr;
                                }
                            }
                        }
                        mergedLinks[name].Add(nt);
                        linkEndpoints.Add((a, b));
                    }
                    else if (name == "PATTERNS" || name == "CURVES")
                    {
                        var map = name == "PATTERNS" ? remapPat[i] : remapCurve[i];
                        var nt = (string[])t.Clone();
                        nt[0] = map[t[0]];
                        (name == "PATTERNS" ? mergedPat : mergedCurve).Add(nt);
                    }
                    else if (NodeAux.Contains(name))
                    {
                        string nid = MapNode(i, t[0]);
                        if (nid.Length == 0) { errors.Add($"DANGLING_REF: [{name}] 노드 '{t[0]}' 부재."); continue; }
                        var nt = (string[])t.Clone(); nt[0] = nid;
                        auxOut[name].Add(nt);
                    }
                    else if (LinkAux.Contains(name))
                    {
                        if (!remapLink[i].TryGetValue(t[0], out string lr)) { errors.Add($"DANGLING_REF: [{name}] 링크 '{t[0]}' 부재."); continue; }
                        var nt = (string[])t.Clone(); nt[0] = lr;
                        auxOut[name].Add(nt);
                    }
                    else if (name == "TAGS")
                    {
                        string nid = MapNode(i, t[0]);
                        string lid = remapLink[i].TryGetValue(t[0], out string lr2) ? lr2 : "";
                        if (nid.Length == 0 && lid.Length == 0) { errors.Add($"DANGLING_REF: [TAGS] '{t[0]}' 노드/링크 모두 부재."); continue; }
                        var nt = (string[])t.Clone(); nt[0] = nid.Length > 0 ? nid : lid;
                        auxOut[name].Add(nt);
                    }
                    else if (auxOut.ContainsKey(name))
                    {
                        auxOut[name].Add(t);
                    }
                    else
                    {
                        errors.Add($"OPAQUE_REFERENCE: 미지원 섹션 [{name}] — 거절(미지 rewrite 금지).");
                    }
                }
            }
        }
        foreach (var kv in weldReplace)
        {
            string kind = req.Connects.First(c => c.TargetId == kv.Key).Kind.ToUpperInvariant();
            mergedNodes[kind].Add(kv.Value);
            mergedNodeIds.Add(kv.Key); mergedNodeKind[kv.Key] = kind;
            losses.Add(new NetMergeLoss("WELD_EXPLICIT", $"{kv.Key} 명시 병합 정의(자동 weld 아님·incident links typed rewrite)."));
        }
        if (errors.Count > 0) return Fail(errors);

        var parent = mergedNodeIds.ToDictionary(n => n, n => n, IdCmp);
        string Find(string x) { while (!IdCmp.Equals(parent[x], x)) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        void Union(string a, string b) { var ra = Find(a); var rb = Find(b); if (!IdCmp.Equals(ra, rb)) parent[ra] = rb; }
        var degree = mergedNodeIds.ToDictionary(n => n, _ => 0, IdCmp);
        foreach (var (a, b) in linkEndpoints) { Union(a, b); degree[a]++; degree[b]++; }
        var compNodes = new Dictionary<string, List<string>>(IdCmp);
        foreach (var n in mergedNodeIds)
        {
            string r = Find(n);
            if (!compNodes.ContainsKey(r)) compNodes[r] = new List<string>();
            compNodes[r].Add(n);
        }
        var compLinks = new Dictionary<string, int>(IdCmp);
        var pairCount = new Dictionary<string, int>(IdCmp);
        foreach (var (a, b) in linkEndpoints)
        {
            string r = Find(a);
            compLinks[r] = compLinks.TryGetValue(r, out int v) ? v + 1 : 1;
            string pair = string.CompareOrdinal(a, b) < 0 ? a + "|" + b : b + "|" + a;
            pairCount[pair] = pairCount.TryGetValue(pair, out int pv) ? pv + 1 : 1;
        }
        var components = new List<ComponentReport>();
        int ci2 = 0;
        foreach (var kv in compNodes.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            int supplies = kv.Value.Count(n => mergedNodeKind[n] == "RESERVOIRS" || mergedNodeKind[n] == "TANKS");
            int isolated = kv.Value.Count(n => degree[n] == 0);
            int parallel = pairCount.Count(p => p.Value > 1 && IdCmp.Equals(Find(p.Key.Split('|')[0]), kv.Key));
            components.Add(new ComponentReport(ci2++, kv.Value.Count, compLinks.TryGetValue(kv.Key, out int lv) ? lv : 0, supplies, isolated, parallel));
        }
        losses.Add(new NetMergeLoss("STRUCTURE_NOT_VALIDITY", "성분 보고는 구조 완결만 — 수리 해석 타당성 별도(해석 경로 부재)."));
        string preview = $"소스 {req.Sources.Count} · 모드={req.Mode} · 충돌 {conflicts.Count} · 개명 {remapPlan.Count(r => r.Contains("→") && !r.StartsWith("connect"))} · 노드 {mergedNodeIds.Count} · 링크 {linkEndpoints.Count} · 성분 {components.Count}";

        if (req.Operation == NetMergeOperation.Draft)
            return new NetMergeResult(Array.Empty<string>(), losses, conflicts, remapPlan, components, preview, "", "", "");

        if (System.IO.File.Exists(req.TargetPath))
            return Fail(new List<string> { "OUTPUT_COLLISION: 후보 경로 존재 — 새 경로만(원본·기존 덮어쓰기 금지)." });
        var sb = new StringBuilder();
        sb.Append("[TITLE]\nNetMearge candidate — ").Append(req.SourceRevision).Append('\n');
        foreach (string k in NodeSecs)
        {
            if (mergedNodes[k].Count == 0) continue;
            sb.Append('[').Append(k).Append("]\n");
            foreach (var t in mergedNodes[k]) sb.Append(string.Join(" ", t)).Append('\n');
        }
        foreach (string k in LinkSecs)
        {
            if (mergedLinks[k].Count == 0) continue;
            sb.Append('[').Append(k).Append("]\n");
            foreach (var t in mergedLinks[k]) sb.Append(string.Join(" ", t)).Append('\n');
        }
        if (mergedPat.Count > 0) { sb.Append("[PATTERNS]\n"); foreach (var t in mergedPat) sb.Append(string.Join(" ", t)).Append('\n'); }
        if (mergedCurve.Count > 0) { sb.Append("[CURVES]\n"); foreach (var t in mergedCurve) sb.Append(string.Join(" ", t)).Append('\n'); }
        foreach (string sec in GlobalSecs)
            if (globalAdopt.TryGetValue(sec, out string gv) && gv.Length > 0)
                sb.Append('[').Append(sec).Append("]\n").Append(gv).Append('\n');
        foreach (var kv in auxOut)
        {
            if (kv.Value.Count == 0) continue;
            sb.Append('[').Append(kv.Key).Append("]\n");
            foreach (var t in kv.Value) sb.Append(string.Join(" ", t)).Append('\n');
        }
        sb.Append("[END]\n");
        byte[] candidate = Encoding.UTF8.GetBytes(sb.ToString());
        string candHash = SwmmSnapshotParser.Sha256Hex(candidate);
        System.IO.File.WriteAllBytes(req.TargetPath, candidate);
        if (SwmmSnapshotParser.Sha256Hex(System.IO.File.ReadAllBytes(req.TargetPath)) != candHash)
            return new NetMergeResult(new[] { "ROUNDTRIP_ERROR: 후보 readback 해시 불일치 — 부분 효과 보존." }, losses, conflicts, remapPlan, components, preview, "", "", "");
        for (int i = 0; i < req.Sources.Count; i++)
            if (SwmmSnapshotParser.Sha256Hex(req.Sources[i].Bytes) != req.Sources[i].Hash)
                return new NetMergeResult(new[] { "EXTERNAL_MODIFIED: 소스 바이트 변경 감지." }, losses, conflicts, remapPlan, components, preview, "", "", "");
        string receiptPath = req.TargetPath + ".receipt.txt";
        var rcpt = new StringBuilder();
        rcpt.Append("#NetMearge revision receipt\n");
        rcpt.Append("revision=").Append(req.SourceRevision).Append(" mode=").Append(req.Mode).Append('\n');
        for (int i = 0; i < req.Sources.Count; i++)
            rcpt.Append("source|").Append(i).Append('|').Append(req.Sources[i].SourceId).Append('|').Append(req.Sources[i].Hash).Append('\n');
        foreach (string c in conflicts) rcpt.Append("conflict|").Append(c).Append('\n');
        foreach (string r in remapPlan) rcpt.Append("remap|").Append(r).Append('\n');
        foreach (var c in components) rcpt.Append("component|").Append(c.Index).Append("|nodes=").Append(c.Nodes).Append("|links=").Append(c.Links).Append("|supplies=").Append(c.Supplies).Append("|isolated=").Append(c.Isolated).Append("|parallel=").Append(c.ParallelPipes).Append('\n');
        rcpt.Append("candidateHash=").Append(candHash).Append('\n');
        System.IO.File.WriteAllText(receiptPath, rcpt.ToString(), new UTF8Encoding(false));
        string receipt = $"PUBLISH VERIFIED nodes={mergedNodeIds.Count} links={linkEndpoints.Count} components={components.Count} readback해시일치 원본불변 새경로";
        return new NetMergeResult(Array.Empty<string>(), losses, conflicts, remapPlan, components, preview, req.TargetPath, receiptPath, receipt);
    }
}