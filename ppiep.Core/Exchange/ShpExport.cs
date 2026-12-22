using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum ShpShapeKind { Point, PolyLine, Polygon }
public enum ShpClosedPolicy { AsPolyLine, AsPolygon }
public enum ShpExportMode { Plan, Export }

public sealed record ShpPoint2(double X, double Y);

public sealed record ShpExportEntity(
    string Id, string Owner, ShpShapeKind Kind,
    IReadOnlyList<IReadOnlyList<ShpPoint2>> Parts, bool Closed,
    IReadOnlyDictionary<string, string> Attributes);

public sealed record ShpExportRequest(
    IReadOnlyList<ShpExportEntity> Entities, string SourceRevision, string Crs,
    DbfCodec Codec, ShpClosedPolicy ClosedPolicy, ShpExportMode Mode,
    string TargetDir, string BaseName, TargetConflictPolicy? Conflict);

public sealed record ShpGroupPlan(string Kind, string BaseName, int EntityCount, IReadOnlyList<string> Schema);
public sealed record ShpExportLoss(string Kind, string Detail);

public sealed record ShpExportResult(
    IReadOnlyList<string> Errors, IReadOnlyList<ShpExportLoss> Losses,
    IReadOnlyList<ShpGroupPlan> Groups, string Preview,
    string ManifestPath, string CommitReceipt, IReadOnlyList<string> PublishedFiles);

public static class ShpExportEngine
{
    private static Encoding GetEnc(DbfCodec c) => c switch
    {
        DbfCodec.Ascii => Encoding.ASCII,
        DbfCodec.Utf8 => new UTF8Encoding(false),
        _ => Encoding.GetEncoding(949),
    };

    private static void WBe(BinaryWriter w, int v) { w.Write((byte)(v >> 24)); w.Write((byte)(v >> 16)); w.Write((byte)(v >> 8)); w.Write((byte)v); }

    private static double SignedArea(IReadOnlyList<ShpPoint2> ring)
    {
        double a = 0;
        for (int i = 0; i < ring.Count - 1; i++)
            a += ring[i].X * ring[i + 1].Y - ring[i + 1].X * ring[i].Y;
        return a / 2.0;
    }

    public static ShpExportResult Run(ShpExportRequest req)
    {
        req = req with { Entities = req.Entities ?? Array.Empty<ShpExportEntity>() };
        var errors = new List<string>();
        var losses = new List<ShpExportLoss>();
        var noGroups = new List<ShpGroupPlan>();
        var noFiles = new List<string>();
        ShpExportResult Fail(List<string> e) => new ShpExportResult(e, losses, noGroups, "", "", "", noFiles);

        if (req.Entities.Count == 0) errors.Add("선택 0건 — NOT_APPLIED.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SourceRevision 명시 필수(STALE).");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS 선언 필수(추정·변환 경로 부재·기록만).");
        if (string.IsNullOrWhiteSpace(req.BaseName)) errors.Add("파일셋 기본명 명시 필수.");
        if (req.Mode == ShpExportMode.Export && (string.IsNullOrWhiteSpace(req.TargetDir) || !Directory.Exists(req.TargetDir)))
            errors.Add("EXPORT — 대상 디렉터리 명시+존재 필수.");
        if (errors.Count > 0) return Fail(errors);

        var enc = GetEnc(req.Codec);
        var groups = new Dictionary<ShpShapeKind, List<(ShpExportEntity E, List<List<ShpPoint2>> Rings)>>();
        foreach (var e in req.Entities)
        {
            if (e.Parts.Count == 0 || e.Parts.Any(p => p.Count == 0)) { errors.Add($"INVALID_RING: {e.Id} 빈 part — 거절."); continue; }
            ShpShapeKind target = e.Kind;
            var rings = e.Parts.Select(p => p.ToList()).ToList();
            if (e.Kind == ShpShapeKind.Point)
            {
                if (e.Parts.Count != 1 || e.Parts[0].Count != 1) errors.Add($"Point {e.Id}: 정확히 1점 필수.");
            }
            else if (e.Kind == ShpShapeKind.PolyLine && e.Closed && req.ClosedPolicy == ShpClosedPolicy.AsPolygon)
            {
                target = ShpShapeKind.Polygon;
                losses.Add(new ShpExportLoss("CLOSED_AS_POLYGON", $"{e.Id} 닫힌 선→면 명시 선택."));
            }
            else if (e.Kind == ShpShapeKind.PolyLine && e.Closed && req.ClosedPolicy == ShpClosedPolicy.AsPolyLine)
            {
                losses.Add(new ShpExportLoss("CLOSED_AS_LINE", $"{e.Id} 닫힌 선→선 명시 선택(폴리곤화 안 함)."));
            }
            if (target == ShpShapeKind.Polygon)
            {
                bool ok = true;
                for (int pi = 0; pi < rings.Count; pi++)
                {
                    var r = rings[pi];
                    bool closed = e.Closed;
                    if (!closed) { errors.Add($"INVALID_RING: {e.Id} part{pi} 열린 ring — 자동 폐합 금지·거절."); ok = false; break; }
                    if (r.First().X != r.Last().X || r.First().Y != r.Last().Y)
                    {
                        r.Add(new ShpPoint2(r[0].X, r[0].Y));
                        losses.Add(new ShpExportLoss("RING_CLOSED_NORMALIZED", $"{e.Id} part{pi} 폐합점 추가(명시 닫힘·형식 정규화)."));
                    }
                    if (r.Count < 4 || Math.Abs(SignedArea(r)) < 1e-15) { errors.Add($"INVALID_RING: {e.Id} part{pi} 퇴화 ring."); ok = false; break; }
                    double a = SignedArea(r);
                    bool wantCcw = pi > 0;
                    if ((a > 0) != wantCcw)
                    {
                        r.Reverse();
                        losses.Add(new ShpExportLoss("RING_ORIENTATION", $"{e.Id} part{pi} 방향 정규화(outer CW·hole CCW·multipart/홀 보존)."));
                    }
                }
                if (!ok) continue;
            }
            if (!groups.ContainsKey(target)) groups[target] = new List<(ShpExportEntity, List<List<ShpPoint2>>)>();
            groups[target].Add((e, rings));
        }
        if (errors.Count > 0) return Fail(errors);

        var plans = new List<ShpGroupPlan>();
        var schemas = new Dictionary<ShpShapeKind, List<(string Name, int Len)>>();
        foreach (var kv in groups.OrderBy(k => k.Key))
        {
            var keys = kv.Value.SelectMany(x => x.E.Attributes.Keys).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
            var schema = new List<(string, int)>();
            foreach (string k in keys)
            {
                if (enc.GetByteCount(k) > 10) { errors.Add($"SCHEMA_OVERFLOW: 필드명 '{k}>10B — 거절."); continue; }
                int maxLen = 1;
                foreach (var x in kv.Value)
                {
                    string v = x.E.Attributes.TryGetValue(k, out var val) ? val : "";
                    maxLen = Math.Max(maxLen, enc.GetByteCount(v));
                }
                if (maxLen > 254) { errors.Add($"SCHEMA_OVERFLOW: 필드 '{k}' 최대 {maxLen}B > 254 — 임의 truncation 금지·거절."); continue; }
                schema.Add((k, maxLen));
            }
            int missing = kv.Value.Count(x => keys.Any(k => !x.E.Attributes.ContainsKey(k)));
            if (missing > 0) losses.Add(new ShpExportLoss("MISSING_ATTR", $"{kv.Key}: {missing}엔티티 일부 속성 부재 — 빈 값(손실 사전 산정)."));
            losses.Add(new ShpExportLoss("SCHEMA_PRECALC", $"{kv.Key}: 필드 {schema.Count} [{string.Join(",", schema.Select(s => $"{s.Item1}:{s.Item2}"))}] codec={req.Codec}."));
            string suffix = kv.Key == ShpShapeKind.Point ? "_point" : kv.Key == ShpShapeKind.PolyLine ? "_polyline" : "_polygon";
            plans.Add(new ShpGroupPlan(kv.Key.ToString(), req.BaseName + suffix, kv.Value.Count, schema.Select(s => s.Item1).ToList()));
            schemas[kv.Key] = schema;
        }
        if (errors.Count > 0) return Fail(errors);
        string preview = $"homogeneous 그룹 {plans.Count}\n" + string.Join("\n", plans.Select(p => $" · {p.BaseName}: {p.EntityCount}건 schema=[{string.Join(",", p.Schema)}]"))
            + $"\nCRS={req.Crs}(기록만·변환 없음) codec={req.Codec} ClosedPolicy={req.ClosedPolicy}";

        if (req.Mode == ShpExportMode.Plan)
            return new ShpExportResult(Array.Empty<string>(), losses, plans, preview, "", "", noFiles);

        string staging = Path.Combine(req.TargetDir, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var stagedSets = new List<(ShpShapeKind Kind, string Base, string[] Files)>();
        foreach (var kv in groups.OrderBy(k => k.Key))
        {
            string suffix = kv.Key == ShpShapeKind.Point ? "_point" : kv.Key == ShpShapeKind.PolyLine ? "_polyline" : "_polygon";
            string b = req.BaseName + suffix;
            int shapeType = kv.Key == ShpShapeKind.Point ? 1 : kv.Key == ShpShapeKind.PolyLine ? 3 : 5;
            var entities = kv.Value;
            var shpMs = new MemoryStream();
            var shxMs = new MemoryStream();
            using (var sw = new BinaryWriter(shpMs, Encoding.ASCII, true))
            using (var xw = new BinaryWriter(shxMs, Encoding.ASCII, true))
            {
                long shpHeaderPos = shpMs.Position;
                WBe(sw, 9994); for (int i = 0; i < 5; i++) WBe(sw, 0); WBe(sw, 0);
                sw.Write(1000); sw.Write(shapeType);
                double xmin = double.MaxValue, ymin = double.MaxValue, xmax = double.MinValue, ymax = double.MinValue;
                foreach (var x in entities) foreach (var r in x.Rings) foreach (var p in r)
                { xmin = Math.Min(xmin, p.X); ymin = Math.Min(ymin, p.Y); xmax = Math.Max(xmax, p.X); ymax = Math.Max(ymax, p.Y); }
                sw.Write(xmin); sw.Write(ymin); sw.Write(xmax); sw.Write(ymax);
                sw.Write(0.0); sw.Write(0.0); sw.Write(0.0); sw.Write(0.0);
                WBe(xw, 9994); for (int i = 0; i < 5; i++) WBe(xw, 0); WBe(xw, 0);
                xw.Write(1000); xw.Write(shapeType);
                for (int i = 0; i < 8; i++) xw.Write(0.0);
                int recNum = 1;
                foreach (var x in entities)
                {
                    long recStart = shpMs.Position;
                    var content = new MemoryStream();
                    using (var cw = new BinaryWriter(content, Encoding.ASCII, true))
                    {
                        cw.Write(shapeType);
                        if (shapeType == 1) { cw.Write(x.Rings[0][0].X); cw.Write(x.Rings[0][0].Y); }
                        else
                        {
                            double rxmin = double.MaxValue, rymin = double.MaxValue, rxmax = double.MinValue, rymax = double.MinValue;
                            foreach (var r in x.Rings) foreach (var p in r)
                            { rxmin = Math.Min(rxmin, p.X); rymin = Math.Min(rymin, p.Y); rxmax = Math.Max(rxmax, p.X); rymax = Math.Max(rymax, p.Y); }
                            cw.Write(rxmin); cw.Write(rymin); cw.Write(rxmax); cw.Write(rymax);
                            cw.Write(x.Rings.Count);
                            cw.Write(x.Rings.Sum(r => r.Count));
                            int idx = 0;
                            foreach (var r in x.Rings) { cw.Write(idx); idx += r.Count; }
                            foreach (var r in x.Rings) foreach (var p in r) { cw.Write(p.X); cw.Write(p.Y); }
                        }
                    }
                    byte[] cb = content.ToArray();
                    WBe(sw, recNum); WBe(sw, cb.Length / 2); sw.Write(cb);
                    WBe(xw, (int)(recStart / 2)); WBe(xw, cb.Length / 2);
                    recNum++;
                }
                int shpWords = (int)(shpMs.Position / 2);
                shpMs.Position = 24; WBe(sw, shpWords);
                int shxWords = (int)(shxMs.Position / 2);
                shxMs.Position = 24; WBe(xw, shxWords);
            }
            File.WriteAllBytes(Path.Combine(staging, b + ".shp"), shpMs.ToArray());
            File.WriteAllBytes(Path.Combine(staging, b + ".shx"), shxMs.ToArray());
            var schema = schemas[kv.Key];
            int recLen = 1 + schema.Sum(s => s.Len);
            int headerLen = 32 + schema.Count * 32 + 1;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)0x03); w.Write((byte)126); w.Write((byte)1); w.Write((byte)1);
                w.Write(entities.Count); w.Write((ushort)headerLen); w.Write((ushort)recLen);
                for (int i = 0; i < 17; i++) w.Write((byte)0);
                w.Write((byte)0); w.Write((byte)0); w.Write((byte)0);
                foreach (var f in schema)
                {
                    byte[] nb = new byte[11];
                    byte[] kn = enc.GetBytes(f.Name);
                    Array.Copy(kn, nb, Math.Min(10, kn.Length));
                    w.Write(nb); w.Write((byte)'C');
                    w.Write((byte)0); w.Write((byte)0); w.Write((byte)0); w.Write((byte)0);
                    w.Write((byte)f.Len); w.Write((byte)0);
                    for (int i = 0; i < 14; i++) w.Write((byte)0);
                }
                w.Write((byte)0x0D);
                foreach (var x in entities)
                {
                    w.Write((byte)' ');
                    foreach (var f in schema)
                    {
                        string v = x.E.Attributes.TryGetValue(f.Name, out var val) ? val : "";
                        byte[] vb = enc.GetBytes(v);
                        byte[] buf = new byte[f.Len];
                        for (int i = 0; i < f.Len; i++) buf[i] = (byte)' ';
                        Array.Copy(vb, buf, vb.Length);
                        w.Write(buf);
                    }
                }
                File.WriteAllBytes(Path.Combine(staging, b + ".dbf"), ms.ToArray());
            }
            stagedSets.Add((kv.Key, b, new[] { b + ".shp", b + ".shx", b + ".dbf" }));
        }
        foreach (var set in stagedSets)
        {
            var vreq = new ShpMapRequest(staging, set.Base, ShpWorkMode.FullSet, req.Codec, req.Crs,
                req.SourceRevision, ShpOperation.Query, "", Array.Empty<ShpEdit>(), "", null);
            var vr = ShpMapEngine.Run(vreq);
            if (vr.Errors.Count > 0 || vr.Records.Count != groups[set.Kind].Count)
            {
                errors.Add($"ROUNDTRIP_ERROR: staging '{set.Base}' 재파싱 실패 — 게시 중단(staging 보존·자동 파괴적 rollback 금지).");
                return new ShpExportResult(errors, losses, plans, preview, "", "", noFiles);
            }
        }
        var publishTargets = new List<(string Src, string Dst)>();
        foreach (var set in stagedSets)
            foreach (string f in set.Files)
            {
                string dst = Path.Combine(req.TargetDir, f);
                if (File.Exists(dst))
                {
                    if (req.Conflict == null)
                    {
                        errors.Add($"OUTPUT_COLLISION: '{f}' 존재 — 명시 선택 필수(전체 중단·부분 게시 금지).");
                        return new ShpExportResult(errors, losses, plans, preview, "", "", noFiles);
                    }
                    if (req.Conflict == TargetConflictPolicy.SeparateName) dst = Separate(dst);
                }
                publishTargets.Add((Path.Combine(staging, f), dst));
            }
        string manifestPath = Path.Combine(req.TargetDir, req.BaseName + ".shp.manifest.txt");
        if (File.Exists(manifestPath))
        {
            if (req.Conflict == null)
            {
                errors.Add("OUTPUT_COLLISION: manifest 존재 — 명시 선택 필수(전체 중단).");
                return new ShpExportResult(errors, losses, plans, preview, "", "", noFiles);
            }
            if (req.Conflict == TargetConflictPolicy.SeparateName) manifestPath = Separate(manifestPath);
        }
        var published = new List<string>();
        foreach (var pt in publishTargets)
        {
            string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(pt.Src));
            File.Copy(pt.Src, pt.Dst, true);
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(pt.Dst)) != hash)
            {
                errors.Add("ROUNDTRIP_ERROR: 게시 readback 해시 불일치 — 부분 효과 보존·자동 재시도 금지.");
                return new ShpExportResult(errors, losses, plans, preview, "", "", published);
            }
            published.Add(Path.GetFileName(pt.Dst));
        }
        var sb = new StringBuilder();
        sb.Append("#ShpExport manifest — homogeneous 파일셋·commit receipt\n");
        sb.Append("revision=").Append(req.SourceRevision).Append(" crs=").Append(req.Crs).Append(" codec=").Append(req.Codec).Append('\n');
        foreach (var p in plans) sb.Append("group|").Append(p.BaseName).Append('|').Append(p.EntityCount).Append('|').Append(string.Join(",", p.Schema)).Append('\n');
        foreach (var l in losses) sb.Append("loss|").Append(l.Kind).Append('|').Append(l.Detail).Append('\n');
        foreach (string f in published) sb.Append("file|").Append(f).Append('|').Append(SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(Path.Combine(req.TargetDir, f)))).Append('\n');
        File.WriteAllText(manifestPath, sb.ToString(), new UTF8Encoding(false));
        string receipt = $"COMMIT VERIFIED sets={stagedSets.Count} files={published.Count} readback해시일치 staging검증통과 CAD불변";
        return new ShpExportResult(Array.Empty<string>(), losses, plans, preview, manifestPath, receipt, published);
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