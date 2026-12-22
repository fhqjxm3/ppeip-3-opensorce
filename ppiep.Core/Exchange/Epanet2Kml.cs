using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace ppiep.Core;

public enum EpanetAltitudePolicy { Omit, AbsoluteWithDatum }
public enum Epanet2KmlMode { Publish, Launch }

public sealed record EpanetNode(string Id, string Kind, double? Elevation, double? X, double? Y, int SourceLine);
public sealed record EpanetLink(string Id, string Kind, string From, string To,
    IReadOnlyList<(double X, double Y)> Vertices, int SourceLine);

public sealed record Epanet2KmlRequest(
    byte[] InpBytes, string InpHash, string ParserProfile, string SourceCrs,
    GeodeticAxisOrder AxisOrder, EpanetAltitudePolicy Altitude, string Datum,
    string SourceRevision, Epanet2KmlMode Mode, string TargetPath,
    TargetConflictPolicy? Conflict, ViewerPolicy Viewer, string ViewerUrl);

public sealed record EpanetLoss(string Kind, string Detail);

public sealed record Epanet2KmlResult(
    IReadOnlyList<string> Errors, IReadOnlyList<EpanetLoss> Losses,
    IReadOnlyList<EpanetNode> Nodes, IReadOnlyList<EpanetLink> Links,
    string Preview, string MainPath, string ManifestPath, string MainReceipt, string ViewerReceipt);

public static class Epanet2KmlEngine
{
    private static readonly XNamespace Kml = "http://www.opengis.net/kml/2.2";

    public static (List<EpanetNode> Nodes, List<EpanetLink> Links, List<string> Errors) Parse(byte[] inp, string profile, bool strictMap = false)
    {
        var nodes = new List<EpanetNode>();
        var linkRaw = new List<(string Id, string Kind, string From, string To, int Ln)>();
        var errors = new List<string>();
        var coords = new Dictionary<string, (double X, double Y)>(StringComparer.Ordinal);
        var vertices = new Dictionary<string, List<(double X, double Y)>>(StringComparer.Ordinal);
        string text = Encoding.UTF8.GetString(inp).TrimStart('\uFEFF');
        string[] lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        string section = "";
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            int semi = line.IndexOf(';');
            if (semi >= 0) line = line.Substring(0, semi).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("["))
            {
                int close = line.IndexOf(']');
                section = close > 1 ? line.Substring(1, close - 1).ToUpperInvariant() : "";
                continue;
            }
            var tok = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tok.Length == 0) continue;
            int ln = i + 1;
            double? D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : (double?)null;
            if (section == "JUNCTIONS" || section == "RESERVOIRS" || section == "TANKS")
            {
                double? elev = tok.Length > 1 ? D(tok[1]) : null;
                nodes.Add(new EpanetNode(tok[0], section, elev, null, null, ln));
            }
            else if (section == "COORDINATES")
            {
                if (tok.Length < 3) { errors.Add($"PARSE_ERROR: [COORDINATES] 행 {ln} 토큰 부족."); continue; }
                var x = D(tok[1]); var y = D(tok[2]);
                if (x == null || y == null) { errors.Add($"PARSE_ERROR: [COORDINATES] 행 {ln} 수치 아님."); continue; }
                if (strictMap && coords.ContainsKey(tok[0]))
                    errors.Add($"[COORDINATES] 행 {ln}: {tok[0]} 좌표가 중복됩니다.");
                else
                    coords[tok[0]] = (x.Value, y.Value);
            }
            else if (section == "VERTICES")
            {
                if (tok.Length < 3) { errors.Add($"PARSE_ERROR: [VERTICES] 행 {ln} 토큰 부족."); continue; }
                var x = D(tok[1]); var y = D(tok[2]);
                if (x == null || y == null) { errors.Add($"PARSE_ERROR: [VERTICES] 행 {ln} 수치 아님."); continue; }
                if (!vertices.ContainsKey(tok[0])) vertices[tok[0]] = new List<(double, double)>();
                vertices[tok[0]].Add((x.Value, y.Value));
            }
            else if (section == "PIPES" || section == "PUMPS" || section == "VALVES")
            {
                if (tok.Length < 3) { errors.Add($"PARSE_ERROR: [{section}] 행 {ln} 양단점 부재."); continue; }
                linkRaw.Add((tok[0], section, tok[1], tok[2], ln));
            }
        }
        if (strictMap)
        {
            var nodeIds = new HashSet<string>(nodes.Select(n => n.Id), StringComparer.Ordinal);
            var linkIds = new HashSet<string>(linkRaw.Select(l => l.Id), StringComparer.Ordinal);
            foreach (string id in coords.Keys.Where(id => !nodeIds.Contains(id)))
                errors.Add($"[COORDINATES]: 등록되지 않은 노드 {id}.");
            foreach (string id in vertices.Keys.Where(id => !linkIds.Contains(id)))
                errors.Add($"[VERTICES]: 등록되지 않은 링크 {id}.");
        }
        for (int i = 0; i < nodes.Count; i++)
        {
            if (coords.TryGetValue(nodes[i].Id, out var c))
                nodes[i] = nodes[i] with { X = c.X, Y = c.Y };
        }
        var links = linkRaw.Select(r => new EpanetLink(r.Id, r.Kind, r.From, r.To,
            vertices.TryGetValue(r.Id, out var vv) ? vv : new List<(double, double)>(), r.Ln)).ToList();
        return (nodes, links, errors);
    }

    public static Epanet2KmlResult Run(Epanet2KmlRequest req)
    {
        var errors = new List<string>();
        var losses = new List<EpanetLoss>();
        var noNodes = new List<EpanetNode>();
        var noLinks = new List<EpanetLink>();
        Epanet2KmlResult Fail(List<string> e) => new Epanet2KmlResult(e, losses, noNodes, noLinks, "", "", "", "", "");

        if (req.InpBytes == null || req.InpBytes.Length == 0) errors.Add("frozen INP bytes 필수.");
        if (string.IsNullOrWhiteSpace(req.ParserProfile)) errors.Add("parser profile 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SourceRevision 명시 필수(STALE).");
        if (string.IsNullOrWhiteSpace(req.SourceCrs)) errors.Add("CRS_UNKNOWN: CRS 미선언.");
        else if (req.SourceCrs.Trim().ToUpperInvariant() != "EPSG:4326") errors.Add($"CRS_UNKNOWN: '{req.SourceCrs}' — 4326 항등만(변환 경로 부재).");
        if (req.Altitude == EpanetAltitudePolicy.AbsoluteWithDatum && string.IsNullOrWhiteSpace(req.Datum))
            errors.Add("VERTICAL_UNRESOLVED: Absolute 고도 — datum 명시 필수.");
        if (req.Mode == Epanet2KmlMode.Publish)
        {
            if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("대상 경로 명시 필수.");
            else if (!req.TargetPath.EndsWith(".kml", StringComparison.OrdinalIgnoreCase)) errors.Add("확장자 .kml 필수(오도 확장자 거절).");
        }
        if (req.Mode == Epanet2KmlMode.Launch && req.Viewer == ViewerPolicy.LaunchAfterVerify && string.IsNullOrWhiteSpace(req.ViewerUrl))
            errors.Add("LAUNCH — viewer URL 명시 필수(의도 receipt).");
        if (errors.Count > 0) return Fail(errors);

        string actualHash = SwmmSnapshotParser.Sha256Hex(req.InpBytes!);
        if (!string.IsNullOrWhiteSpace(req.InpHash) && !string.Equals(actualHash, req.InpHash, StringComparison.OrdinalIgnoreCase))
            return Fail(new List<string> { "STALE: frozen INP 해시 불일치 — 원본 동결 위반." });

        var (nodes, links, parseErrors) = Parse(req.InpBytes!, req.ParserProfile);
        if (parseErrors.Count > 0) return Fail(parseErrors);
        if (nodes.Count == 0 && links.Count == 0) return Fail(new List<string> { "파싱 결과 0건 — NOT_APPLIED." });

        var nodeById = nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var okLinks = new List<EpanetLink>();
        var excluded = new List<string>();
        foreach (var l in links)
        {
            if (!nodeById.ContainsKey(l.From) || !nodeById.ContainsKey(l.To))
            { errors.Add($"DANGLING_REF: link:{l.Id} 양단점 '{l.From}'/'{l.To}' 노드 부재(토폴로지 부재)."); continue; }
            var nf = nodeById[l.From]; var nt = nodeById[l.To];
            if (nf.X == null || nt.X == null)
            {
                excluded.Add(l.Id);
                losses.Add(new EpanetLoss("MISSING_COORDINATES", $"link:{l.Id} 단점 좌표 부재(노드 존재·위치 부재) — 제외(토폴로지 보존)."));
                continue;
            }
            okLinks.Add(l);
        }
        var okNodes = nodes.Where(n => n.X != null).ToList();
        foreach (var n in nodes.Where(n => n.X == null))
            losses.Add(new EpanetLoss("MISSING_COORDINATES", $"node:{n.Id} 좌표 부재 — 제외(토폴로지 보존·행 {n.SourceLine})."));
        if (errors.Count > 0) return Fail(errors);
        if (okNodes.Count == 0 && okLinks.Count == 0) return Fail(new List<string> { "좌표 보유 형상 0건 — NOT_APPLIED." });

        (double Lon, double Lat) Map(double x, double y) =>
            req.AxisOrder == GeodeticAxisOrder.LonLat ? (x, y) : (y, x);
        foreach (var n in okNodes)
        {
            var m = Map(n.X!.Value, n.Y!.Value);
            if (m.Lon < -180 || m.Lon > 180 || m.Lat < -90 || m.Lat > 90)
                return Fail(new List<string> { $"좌표 범위 초과 node:{n.Id} — 거절." });
        }
        var allLons = okNodes.Select(n => Map(n.X!.Value, n.Y!.Value).Lon).ToList();
        foreach (var l in okLinks)
        {
            var nf = nodeById[l.From]; var nt = nodeById[l.To];
            allLons.Add(Map(nf.X!.Value, nf.Y!.Value).Lon);
            allLons.Add(Map(nt.X!.Value, nt.Y!.Value).Lon);
            foreach (var v in l.Vertices) allLons.Add(Map(v.X, v.Y).Lon);
        }
        for (int i = 1; i < allLons.Count; i++)
            if (Math.Abs(allLons[i] - allLons[i - 1]) > 180)
                return Fail(new List<string> { "ANTIMERIDIAN_UNRESOLVED: 항자오선 표현 profile 부재(명세 unknown) — 보류 거절." });
        if (req.Altitude == EpanetAltitudePolicy.Omit)
        {
            if (okNodes.Any(n => n.Elevation != null))
                losses.Add(new EpanetLoss("ALTITUDE_OMITTED", "Omit 정책 — 노드 elevation 생략(2D)."));
        }
        else
        {
            foreach (var n in okNodes.Where(n => n.Elevation == null))
                return Fail(new List<string> { $"VERTICAL_UNRESOLVED: node:{n.Id} elevation 부재 — Absolute 불가." });
            if (okLinks.Count > 0)
                losses.Add(new EpanetLoss("ALTITUDE_UNSUPPORTED_LINK", "링크 고도 미지원 — 2D LineString(노드만 Absolute)."));
        }

        string Fmt(double v) => v.ToString("0.########", CultureInfo.InvariantCulture);
        var doc = new XElement(Kml + "kml",
            new XElement(Kml + "Document",
                new XElement(Kml + "name", "Epanet2Kml — " + req.SourceRevision)));
        var document = doc.Element(Kml + "Document")!;
        var placemarks = new List<(string FeatureId, XElement Placemark)>();
        foreach (var n in okNodes)
        {
            var m = Map(n.X!.Value, n.Y!.Value);
            string coord = req.Altitude == EpanetAltitudePolicy.AbsoluteWithDatum
                ? $"{Fmt(m.Lon)},{Fmt(m.Lat)},{Fmt(n.Elevation!.Value)}"
                : $"{Fmt(m.Lon)},{Fmt(m.Lat)}";
            var pm = new XElement(Kml + "Placemark",
                new XElement(Kml + "name", "node:" + n.Id),
                new XElement(Kml + "ExtendedData",
                    new XElement(Kml + "Data", new XAttribute("name", "featureId"), new XElement(Kml + "value", "node:" + n.Id)),
                    new XElement(Kml + "Data", new XAttribute("name", "kind"), new XElement(Kml + "value", n.Kind)),
                    new XElement(Kml + "Data", new XAttribute("name", "sourceLine"), new XElement(Kml + "value", n.SourceLine)),
                    new XElement(Kml + "Data", new XAttribute("name", "elevation"), new XElement(Kml + "value", n.Elevation?.ToString(CultureInfo.InvariantCulture) ?? ""))),
                new XElement(Kml + "Point", new XElement(Kml + "coordinates", coord)));
            if (req.Altitude == EpanetAltitudePolicy.AbsoluteWithDatum)
                pm.Element(Kml + "Point")!.Add(new XElement(Kml + "altitudeMode", "absolute"));
            placemarks.Add(("node:" + n.Id, pm));
        }
        foreach (var l in okLinks)
        {
            var nf = nodeById[l.From]; var nt = nodeById[l.To];
            var pts = new List<(double X, double Y)> { (nf.X!.Value, nf.Y!.Value) };
            pts.AddRange(l.Vertices);
            pts.Add((nt.X!.Value, nt.Y!.Value));
            string coordStr = string.Join(" ", pts.Select(p => { var m = Map(p.X, p.Y); return $"{Fmt(m.Lon)},{Fmt(m.Lat)}"; }));
            var pm = new XElement(Kml + "Placemark",
                new XElement(Kml + "name", "link:" + l.Id),
                new XElement(Kml + "ExtendedData",
                    new XElement(Kml + "Data", new XAttribute("name", "featureId"), new XElement(Kml + "value", "link:" + l.Id)),
                    new XElement(Kml + "Data", new XAttribute("name", "kind"), new XElement(Kml + "value", l.Kind)),
                    new XElement(Kml + "Data", new XAttribute("name", "from"), new XElement(Kml + "value", l.From)),
                    new XElement(Kml + "Data", new XAttribute("name", "to"), new XElement(Kml + "value", l.To)),
                    new XElement(Kml + "Data", new XAttribute("name", "sourceLine"), new XElement(Kml + "value", l.SourceLine))),
                new XElement(Kml + "LineString", new XElement(Kml + "coordinates", coordStr)));
            placemarks.Add(("link:" + l.Id, pm));
        }
        foreach (var p in placemarks) document.Add(p.Placemark);
        string preview = $"nodes={okNodes.Count}/{nodes.Count} links={okLinks.Count}/{links.Count} 제외={excluded.Count} 축={req.AxisOrder} 고도={req.Altitude}";

        if (req.Mode == Epanet2KmlMode.Launch)
        {
            string vr = req.Viewer == ViewerPolicy.LaunchAfterVerify
                ? $"VIEWER_INTENT url={req.ViewerUrl} (LAUNCH 모드·무쓰기·별도 capability)"
                : "VIEWER_NOT_REQUESTED";
            return new Epanet2KmlResult(Array.Empty<string>(), losses, nodes, links, preview, "", "", "", vr);
        }

        string target = req.TargetPath;
        if (File.Exists(target))
        {
            if (req.Conflict == null) return Fail(new List<string> { $"OUTPUT_COLLISION: '{Path.GetFileName(target)}' 존재 — 명시 선택 필수." });
            if (req.Conflict == TargetConflictPolicy.SeparateName) target = Separate(target);
        }
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            doc.Save(staging);
            var back = XDocument.Load(staging);
            var backIds = back.Descendants(Kml + "Data")
                .Where(d => (string?)d.Attribute("name") == "featureId")
                .Select(d => d.Element(Kml + "value")?.Value ?? "").ToList();
            var expected = placemarks.Select(p => p.FeatureId).ToList();
            if (!backIds.SequenceEqual(expected))
                return new Epanet2KmlResult(new[] { "XML_INVALID: 재파싱 feature 매핑 불일치 — 게시 중단(staging 보존)." }, losses, nodes, links, preview, "", "", "", "");
            string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
            if (File.Exists(target)) File.Replace(staging, target, null);
            else File.Move(staging, target);
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target)) != hash)
                return new Epanet2KmlResult(new[] { "ROUNDTRIP_ERROR: 게시 해시 불일치 — 부분 효과 보존." }, losses, nodes, links, preview, "", "", "", "");
            if (SwmmSnapshotParser.Sha256Hex(req.InpBytes!) != actualHash)
                return new Epanet2KmlResult(new[] { "EXTERNAL_MODIFIED: INP 바이트 변경 감지." }, losses, nodes, links, preview, "", "", "", "");
            string manifestPath = Path.ChangeExtension(target, ".manifest.txt");
            if (File.Exists(manifestPath))
            {
                if (req.Conflict == null) return Fail(new List<string> { "OUTPUT_COLLISION: manifest 존재 — 명시 선택 필수." });
                if (req.Conflict == TargetConflictPolicy.SeparateName) manifestPath = Separate(manifestPath);
            }
            var sb = new StringBuilder();
            sb.Append("#Epanet2Kml manifest — feature 계보·제외 원장\n");
            sb.Append("revision=").Append(req.SourceRevision).Append(" inpHash=").Append(actualHash).Append('\n');
            sb.Append("profile=").Append(req.ParserProfile).Append(" crs=").Append(req.SourceCrs).Append(" axis=").Append(req.AxisOrder).Append(" altitude=").Append(req.Altitude).Append('\n');
            foreach (var p in placemarks) sb.Append("feature|").Append(p.FeatureId).Append('\n');
            foreach (var l in losses) sb.Append("loss|").Append(l.Kind).Append('|').Append(l.Detail).Append('\n');
            File.WriteAllText(manifestPath, sb.ToString(), new UTF8Encoding(false));
            string receipt = $"PUBLISH VERIFIED placemarks={placemarks.Count} nodes={okNodes.Count} links={okLinks.Count} 재파싱일치 INP불변";
            string viewerReceipt = req.Viewer == ViewerPolicy.LaunchAfterVerify && !string.IsNullOrWhiteSpace(req.ViewerUrl)
                ? $"VIEWER_LAUNCH_ATTEMPTED url={req.ViewerUrl} (게시 검증 후 별도·성공 단정 금지)"
                : "VIEWER_NOT_REQUESTED";
            return new Epanet2KmlResult(Array.Empty<string>(), losses, nodes, links, preview, target, manifestPath, receipt, viewerReceipt);
        }
        catch (Exception e)
        {
            return new Epanet2KmlResult(new[] { "XML_INVALID/IO: " + e.Message + " — staging 보존·자동 재시도 금지." }, losses, nodes, links, preview, "", "", "", "");
        }
    }

    private static string Separate(string path)
    {
        string dir = Path.GetDirectoryName(path) ?? ".";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        int n = 1;
        string candidate;
        do { candidate = Path.Combine(dir, $"{name}-{n}{ext}"); n++; } while (File.Exists(candidate));
        return candidate;
    }
}