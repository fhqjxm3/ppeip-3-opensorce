using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace ppiep.Core;

public enum TinExchangeProfile { IndependentCsv, LandXml }

public enum LandXmlMapping { PointsOnly, PointsAndFaces }

public enum TinPrecisionPolicy { Raw, FixedDigits }

public sealed record SurfaceDataset(
    string Id, string Revision, IReadOnlyList<TinVertex> Vertices,
    IReadOnlyList<TinTriangle> Faces, IReadOnlyList<TinRing> Boundaries,
    IReadOnlyList<TinRing> Holes, IReadOnlyList<IReadOnlyList<int>> Breaklines);

public sealed record SurfaceTinRequest(
    SurfaceDataset Dataset, TinExchangeProfile Profile, LandXmlMapping? LandXmlMap,
    TinPrecisionPolicy Precision, int FixedDigits, bool IncludeIdMap,
    string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record TinLossEntry(string Kind, string Detail);

public sealed record SurfaceTinPlan(IReadOnlyList<string> Errors, IReadOnlyList<TinLossEntry> Losses, string Preview);

public sealed record SurfaceTinResult(
    IReadOnlyList<string> Errors, IReadOnlyList<TinLossEntry> Losses,
    string MainPath, string? IdMapPath, string ManifestPath,
    string MainReceipt, string ManifestReceipt);

public static class SurfaceTinExchangeEngine
{
    private static string Inv(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static string Fmt(TinPrecisionPolicy p, int digits, double v) =>
        p == TinPrecisionPolicy.Raw ? Inv(v) : Inv(Math.Round(v, digits));

        public static SurfaceTinPlan Plan(SurfaceTinRequest req)
    {
        var errors = new List<string>();
        var losses = new List<TinLossEntry>();
        var ds = req.Dataset;
        if (string.IsNullOrWhiteSpace(ds.Revision)) errors.Add("STALE: TIN revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("UNKNOWN_EFFECT: 대상 경로 명시 필수.");
        if (ds.Vertices.Count == 0) errors.Add("UNKNOWN_EFFECT: 꼭짓점 0건.");
        string ext = Path.GetExtension(req.TargetPath).ToLowerInvariant();
        if (ext == ".tin")
            errors.Add("MISLEADING_EXTENSION: .tin 요청 거절 — 원제품 .tin 포맷 OUT_OF_SCOPE(호환 약속 금지). 프로필별 .csv/.xml 사용.");
        string expectedExt = req.Profile == TinExchangeProfile.IndependentCsv ? ".csv" : ".xml";
        if (ext != expectedExt)
            errors.Add($"UNSUPPORTED: 프로필 {req.Profile} 확장자 {expectedExt} 필수(현재 '{ext}' — 오도 금지).");
        if (req.Precision == TinPrecisionPolicy.FixedDigits && (req.FixedDigits < 0 || req.FixedDigits > 15))
            errors.Add("UNSUPPORTED: FixedDigits 0–15 명시 필수.");
        if (req.Profile == TinExchangeProfile.LandXml)
        {
            if (req.LandXmlMap == null) errors.Add("UNSUPPORTED: LandXml 매핑(PointsOnly/PointsAndFaces) 명시 필수.");
            if (ds.Holes.Count > 0 || ds.Breaklines.Count > 0)
                errors.Add("UNSUPPORTED: holes/breaklines 보유 데이터셋 — LandXml 매핑 미지원(거절, IndependentCsv 사용).");
            if (req.LandXmlMap == LandXmlMapping.PointsOnly && ds.Faces.Count > 0)
                losses.Add(new TinLossEntry("CONNECTIVITY_LOSS", $"LandXML PointsOnly — 면 {ds.Faces.Count}건 생략(connectivity 손실·명시 매핑)."));
            losses.Add(new TinLossEntry("LANDXML_AXIS_ORDER", "LandXML P = northing(Y) easting(X) elevation(Z) — 명시 매핑(추론 금지)."));
        }
        bool IdxOk(int i) => i >= 0 && i < ds.Vertices.Count;
        foreach (var f in ds.Faces)
            if (!IdxOk(f.A) || !IdxOk(f.B) || !IdxOk(f.C)) errors.Add("STALE: 면 인덱스 범위 밖.");
        foreach (var ring in ds.Boundaries.Concat(ds.Holes))
        {
            if (ring.VertexIndices.Count < 3) errors.Add($"UNSUPPORTED: 링 '{ring.Name}' 꼭짓점 3개 미만.");
            foreach (int i in ring.VertexIndices) if (!IdxOk(i)) errors.Add($"STALE: 링 '{ring.Name}' 인덱스 범위 밖.");
        }
        foreach (var bl in ds.Breaklines)
            foreach (int i in bl) if (!IdxOk(i)) errors.Add("STALE: breakline 인덱스 범위 밖.");
        if (errors.Count > 0)
            return new SurfaceTinPlan(errors, losses, "");
        losses.Add(new TinLossEntry("CONTRACT_ABSENT", "TECH-TIN-001 원문 부재 — 자체 문서화 포맷·구조 자체 검증(정직 기록)."));
        losses.Add(new TinLossEntry("PROPRIETARY_TIN_OUT_OF_SCOPE", "원제품 .tin 호환 미약속 — 독립 교환 파일세트만."));
        if (req.Precision == TinPrecisionPolicy.FixedDigits)
        {
            int affected = ds.Vertices.Count(v => Math.Round(v.X, req.FixedDigits) != v.X || Math.Round(v.Y, req.FixedDigits) != v.Y || Math.Round(v.Z, req.FixedDigits) != v.Z);
            if (affected > 0) losses.Add(new TinLossEntry("PRECISION_LOSS", $"FixedDigits({req.FixedDigits}) — 꼭짓점 {affected}건 반올림 손실."));
        }
        if (!req.IncludeIdMap) losses.Add(new TinLossEntry("IDMAP_NOT_DECLARED", "ID map sidecar 미선언 — 미포함(선언 시만)."));
        string preview = req.Profile == TinExchangeProfile.IndependentCsv ? BuildCsv(req, losses) : BuildLandXml(req);
        return new SurfaceTinPlan(errors, losses, preview);
    }

        public static SurfaceTinResult Export(SurfaceTinRequest req)
    {
        var plan = Plan(req);
        if (plan.Errors.Count > 0)
            return new SurfaceTinResult(plan.Errors, plan.Losses, "", null, "", "", "");
        string main = req.TargetPath;
        string manifest = req.TargetPath + ".manifest.txt";
        string? idmap = req.IncludeIdMap ? req.TargetPath + ".idmap.csv" : null;
        var targets = new List<string> { main, manifest };
        if (idmap != null) targets.Add(idmap);
        foreach (string t in targets)
            if (File.Exists(t) && req.ConflictPolicy == null)
            {
                var errs = new List<string>(plan.Errors) { $"STALE: 기존 대상 '{Path.GetFileName(t)}' 존재 — SeparateName/Replace 명시 선택 필수." };
                return new SurfaceTinResult(errs, plan.Losses, "", null, "", "", "");
            }
        if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
        {
            main = Separate(main);
            manifest = main + ".manifest.txt";
            idmap = req.IncludeIdMap ? main + ".idmap.csv" : null;
        }
        string mainHash = WriteAtomic(main, System.Text.Encoding.UTF8.GetBytes(plan.Preview));
        var readbackErrors = ReadbackCompare(req, main);
        if (readbackErrors.Count > 0)
        {
            var errs = new List<string>(plan.Errors);
            errs.AddRange(readbackErrors);
            return new SurfaceTinResult(errs, plan.Losses, main, null, "", "", "");
        }
        string manifestText = string.Join("\n", plan.Losses.Select(l => $"{l.Kind}|{l.Detail}")) +
            $"\nREVISION|{req.Dataset.Revision}\nTIN불변|원본 보존\n";
        string manifestHash = WriteAtomic(manifest, System.Text.Encoding.UTF8.GetBytes(manifestText));
        string? idmapHash = null;
        if (idmap != null)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Type,Index,Id");
            for (int i = 0; i < req.Dataset.Vertices.Count; i++) sb.AppendLine($"V,{i},v{i}");
            for (int i = 0; i < req.Dataset.Faces.Count; i++) sb.AppendLine($"F,{i},f{i}");
            for (int i = 0; i < req.Dataset.Boundaries.Count; i++) sb.AppendLine($"B,{i},b{i}");
            idmapHash = WriteAtomic(idmap, System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        }
        string mainReceipt = $"FILE|{req.Profile}|vertices={req.Dataset.Vertices.Count}|faces={req.Dataset.Faces.Count}|readback구조정밀도일치|sha256={mainHash.Substring(0, 16)}|TIN불변";
        string manifestReceipt = $"FILE|manifest|손실={plan.Losses.Count}" + (idmapHash != null ? $"|idmap선언포함 sha256={idmapHash.Substring(0, 16)}" : "|idmap미선언") + $"|sha256={manifestHash.Substring(0, 16)}";
        return new SurfaceTinResult(plan.Errors, plan.Losses, main, idmap, manifest, mainReceipt, manifestReceipt);
    }

    private static List<string> ReadbackCompare(SurfaceTinRequest req, string path)
    {
        var errors = new List<string>();
        var ds = req.Dataset;
        if (req.Profile == TinExchangeProfile.IndependentCsv)
        {
            int v = 0, f = 0, b = 0, h = 0, bk = 0;
            var values = new List<string>();
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                var parts = line.Split(',');
                switch (parts[0])
                {
                    case "V": v++; values.Add(string.Join(",", parts.Skip(2))); break;
                    case "F": f++; break;
                    case "B": b++; break;
                    case "H": h++; break;
                    case "BK": bk++; break;
                }
            }
            if (v != ds.Vertices.Count || f != ds.Faces.Count || b != ds.Boundaries.Count || h != ds.Holes.Count || bk != ds.Breaklines.Count)
                errors.Add($"UNKNOWN_EFFECT: readback 구조 불일치(V{v}/F{f}/B{b}/H{h}/BK{bk}) — 부분 효과 보존·자동 rollback 금지.");
            for (int i = 0; i < ds.Vertices.Count && i < values.Count; i++)
            {
                string expect = $"{Fmt(req.Precision, req.FixedDigits, ds.Vertices[i].X)},{Fmt(req.Precision, req.FixedDigits, ds.Vertices[i].Y)},{Fmt(req.Precision, req.FixedDigits, ds.Vertices[i].Z)}";
                if (values[i] != expect) { errors.Add($"UNKNOWN_EFFECT: readback 정밀도 불일치(꼭짓점 {i})."); break; }
            }
        }
        else
        {
            var doc = XDocument.Load(path);
            var ns = XNamespace.Get("http://www.landxml.org/schema/LandXML-1.2");
            int p = doc.Descendants(ns + "P").Count();
            int fc = doc.Descendants(ns + "F").Count();
            int expectFaces = req.LandXmlMap == LandXmlMapping.PointsAndFaces ? ds.Faces.Count : 0;
            if (p != ds.Vertices.Count || fc != expectFaces)
                errors.Add($"UNKNOWN_EFFECT: LandXML readback 구조 불일치(P{p}/F{fc}).");
        }
        return errors;
    }

    private static string BuildCsv(SurfaceTinRequest req, List<TinLossEntry> losses)
    {
        var ds = req.Dataset;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# SurfaceTinExchange IndependentCsv v1 — V,id,x,y,z / F,id,a,b,c / B,id,indices / H,id,indices / BK,id,indices");
        for (int i = 0; i < ds.Vertices.Count; i++)
        {
            var v = ds.Vertices[i];
            sb.AppendLine($"V,v{i},{Fmt(req.Precision, req.FixedDigits, v.X)},{Fmt(req.Precision, req.FixedDigits, v.Y)},{Fmt(req.Precision, req.FixedDigits, v.Z)}");
        }
        for (int i = 0; i < ds.Faces.Count; i++) sb.AppendLine($"F,f{i},{ds.Faces[i].A},{ds.Faces[i].B},{ds.Faces[i].C}");
        foreach (var ring in ds.Boundaries) sb.AppendLine($"B,{ring.Name},{string.Join(",", NormalizeRing(ring, losses))}");
        foreach (var ring in ds.Holes) sb.AppendLine($"H,{ring.Name},{string.Join(",", NormalizeRing(ring, losses))}");
        for (int i = 0; i < ds.Breaklines.Count; i++) sb.AppendLine($"BK,bl{i},{string.Join(",", ds.Breaklines[i])}");
        return sb.ToString();
    }

    private static IReadOnlyList<int> NormalizeRing(TinRing ring, List<TinLossEntry> losses)
    {
        var idx = ring.VertexIndices.ToList();
        if (idx.Count > 0 && idx[0] != idx[idx.Count - 1])
        {
            idx.Add(idx[0]);
            losses.Add(new TinLossEntry("RING_CLOSED", $"링 '{ring.Name}' 미폐쇄 — 정규拓扑 폐쇄(결정론)."));
        }
        return idx;
    }

    private static string BuildLandXml(SurfaceTinRequest req)
    {
        var ds = req.Dataset;
        var ns = XNamespace.Get("http://www.landxml.org/schema/LandXML-1.2");
        var definition = new XElement(ns + "Definition", new XAttribute("surfType", "TIN"));
        var pnts = new XElement(ns + "Pnts");
        for (int i = 0; i < ds.Vertices.Count; i++)
        {
            var v = ds.Vertices[i];
            pnts.Add(new XElement(ns + "P", new XAttribute("id", i + 1),
                $"{Fmt(req.Precision, req.FixedDigits, v.Y)} {Fmt(req.Precision, req.FixedDigits, v.X)} {Fmt(req.Precision, req.FixedDigits, v.Z)}"));
        }
        definition.Add(pnts);
        if (req.LandXmlMap == LandXmlMapping.PointsAndFaces)
        {
            var faces = new XElement(ns + "Faces");
            foreach (var f in ds.Faces) faces.Add(new XElement(ns + "F", $"{f.A + 1} {f.B + 1} {f.C + 1}"));
            definition.Add(faces);
        }
        var doc = new XElement(ns + "LandXML", new XAttribute("version", "1.2"),
            new XElement(ns + "Surfaces",
                new XElement(ns + "Surface", new XAttribute("name", ds.Id), definition)));
        return doc.ToString();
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

    private static string WriteAtomic(string target, byte[] bytes)
    {
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(staging, bytes);
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
        if (hash != SwmmSnapshotParser.Sha256Hex(bytes))
        {
            File.Delete(staging);
            throw new IOException("스테이징 다시 읽기 해시 불일치 — 폐기.");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        return SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
    }
}