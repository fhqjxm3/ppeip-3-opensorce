using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum ShpWorkMode { DbfOnly, FullSet }
public enum DbfCodec { Ascii, Utf8, Cp949 }
public enum ShpOperation { Query, EditDraft, Export }

public sealed record ShpEdit(int RecordIndex, string FieldName, string NewValue);

public sealed record ShpMapRequest(
    string SourceDir, string BaseName, ShpWorkMode WorkMode, DbfCodec Codec, string Crs,
    string SourceRevision, ShpOperation Operation, string DraftDir, IReadOnlyList<ShpEdit> Edits,
    string PublishDir, TargetConflictPolicy? Conflict);

public sealed record ShpFileStatus(string Name, bool Exists, long Size, string Hash);
public sealed record DbfFieldInfo(string Name, char Type, int Length, int Offset);
public sealed record ShpRecordInfo(int Index, int ShapeType, int PointCount);
public sealed record ShpLoss(string Kind, string Detail);

public sealed record ShpMapResult(
    IReadOnlyList<string> Errors, IReadOnlyList<ShpLoss> Losses,
    IReadOnlyList<ShpFileStatus> Inventory, IReadOnlyList<DbfFieldInfo> Fields,
    IReadOnlyList<ShpRecordInfo> Records, string Preview,
    string DraftManifestPath, string DraftReceipt, string PublishReceipt);

public static class ShpMapEngine
{
    static ShpMapEngine()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static Encoding GetEnc(DbfCodec c) => c switch
    {
        DbfCodec.Ascii => Encoding.ASCII,
        DbfCodec.Utf8 => new UTF8Encoding(false),
        _ => Encoding.GetEncoding(949),
    };

    private static int Be32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
    private static int Le32(byte[] b, int o) => b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24);
    private static int Le16(byte[] b, int o) => b[o] | (b[o + 1] << 8);

    public static ShpMapResult Run(ShpMapRequest req)
    {
        req = req with { Edits = req.Edits ?? Array.Empty<ShpEdit>() };
        var errors = new List<string>();
        var losses = new List<ShpLoss>();
        var empty = new List<ShpFileStatus>();
        var noFields = new List<DbfFieldInfo>();
        var noRecs = new List<ShpRecordInfo>();
        ShpMapResult Fail(List<string> e) => new ShpMapResult(e, losses, empty, noFields, noRecs, "", "", "", "");

        if (string.IsNullOrWhiteSpace(req.SourceDir) || !Directory.Exists(req.SourceDir)) errors.Add("원본 디렉터리 명시+존재 필수.");
        if (string.IsNullOrWhiteSpace(req.BaseName)) errors.Add("파일셋 기본명 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SourceRevision 명시 필수(STALE).");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS 선언 필수(변환 경로 부재·기록만).");
        if (errors.Count > 0) return Fail(errors);

        string dbf = Path.Combine(req.SourceDir, req.BaseName + ".dbf");
        string shp = Path.Combine(req.SourceDir, req.BaseName + ".shp");
        string shx = Path.Combine(req.SourceDir, req.BaseName + ".shx");
        var inventory = new List<ShpFileStatus>();
        foreach (string p in new[] { dbf, shp, shx })
        {
            bool ex = File.Exists(p);
            inventory.Add(new ShpFileStatus(Path.GetFileName(p), ex, ex ? new FileInfo(p).Length : 0,
                ex ? SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(p)) : ""));
        }
        if (!File.Exists(dbf)) errors.Add("INCOMPLETE_SET: .dbf 부재 — 두 모드 모두 필수.");
        if (req.WorkMode == ShpWorkMode.FullSet)
        {
            if (!File.Exists(shp)) errors.Add("INCOMPLETE_SET: FullSet — .shp 부재(파일셋 불완전 명시).");
            if (!File.Exists(shx)) errors.Add("INCOMPLETE_SET: FullSet — .shx 부재(파일셋 불완전 명시).");
        }
        else
        {
            if (!File.Exists(shp) || !File.Exists(shx))
                losses.Add(new ShpLoss("DBF_ONLY_MODE", "DbfOnly 모드 — SHP/SHX 부재/미사용 명시(모드 분리 원문)."));
        }
        if (errors.Count > 0) return new ShpMapResult(errors, losses, inventory, noFields, noRecs, "", "", "", "");

        var originalHashes = inventory.Where(i => i.Exists).ToDictionary(i => i.Name, i => i.Hash);
        var enc = GetEnc(req.Codec);

        byte[] dbfBytes = File.ReadAllBytes(dbf);
        if (dbfBytes.Length < 33) return Fail(new List<string> { "DBF 헤더 불완전(<33B) — 거절." });
        int recCount = Le32(dbfBytes, 4);
        int headerLen = Le16(dbfBytes, 8);
        int recLen = Le16(dbfBytes, 10);
        byte langDriver = dbfBytes[29];
        losses.Add(new ShpLoss("CODEC_DECLARED", $"선언 codec={req.Codec} · DBF language driver=0x{langDriver:X2} — 강제 치환 금지(모호성 시 원장)."));
        if (langDriver != 0 && req.Codec == DbfCodec.Ascii && langDriver != 0x01 && langDriver != 0x02 && langDriver != 0x03)
            losses.Add(new ShpLoss("CODE_AMBIGUITY", $"language driver 0x{langDriver:X2} ≠ Ascii 관례 — 선언 유지·치환 금지(모호성 명시)."));
        var fields = new List<DbfFieldInfo>();
        int pos = 32; int fieldOffset = 1;
        while (pos < headerLen - 1 && dbfBytes[pos] != 0x0D)
        {
            if (pos + 32 > dbfBytes.Length) { errors.Add("DBF 필드 기술자 불완전 — 거절."); break; }
            string name = enc.GetString(dbfBytes, pos, 11).TrimEnd('\0', ' ');
            char type = (char)dbfBytes[pos + 11];
            int len = dbfBytes[pos + 16];
            fields.Add(new DbfFieldInfo(name, type, len, fieldOffset));
            fieldOffset += len;
            pos += 32;
        }
        if (errors.Count > 0) return new ShpMapResult(errors, losses, inventory, fields, noRecs, "", "", "", "");
        if (fieldOffset != recLen)
            losses.Add(new ShpLoss("DBF_LENGTH_MISMATCH", $"필드 합 {fieldOffset} ≠ 헤더 레코드 길이 {recLen} — 모호성 명시(보수적 파싱)."));

        var records = new List<ShpRecordInfo>();
        int shapeType = -1;
        if (req.WorkMode == ShpWorkMode.FullSet)
        {
            byte[] shpB = File.ReadAllBytes(shp);
            byte[] shxB = File.ReadAllBytes(shx);
            if (shpB.Length < 100 || shxB.Length < 100) return Fail(new List<string> { "SHP/SHX 헤더 불완전(<100B) — 거절." });
            if (Be32(shpB, 0) != 9994) return Fail(new List<string> { "SHP 파일 코드 9994 아님 — 거절." });
            if (Le32(shpB, 28) != 1000) losses.Add(new ShpLoss("SHP_VERSION_ODD", $"버전 {Le32(shpB, 28)} ≠ 1000 — 명시."));
            shapeType = Le32(shpB, 32);
            int[] supported = { 0, 1, 3, 5, 8 };
            if (Array.IndexOf(supported, shapeType) < 0)
                losses.Add(new ShpLoss("UNSUPPORTED_SHAPE", $"shape type {shapeType} 미지원 — Null/Point/PolyLine/Polygon/MultiPoint만."));
            int shxRecs = (shxB.Length - 100) / 8;
            for (int i = 0; i < shxRecs; i++)
            {
                int offWords = Be32(shxB, 100 + i * 8);
                int lenWords = Be32(shxB, 100 + i * 8 + 4);
                int off = offWords * 2;
                if (off + 8 > shpB.Length) { errors.Add($"SHX 인덱스 범위 밖(레코드 {i}) — 거절."); break; }
                int contentLen = lenWords * 2;
                int rtype = Le32(shpB, off + 8);
                int pts = 0;
                if (rtype == 1 && contentLen >= 20) pts = 1;
                else if ((rtype == 3 || rtype == 5) && contentLen >= 44) pts = Le32(shpB, off + 8 + 40);
                else if (rtype == 8 && contentLen >= 40) pts = Le32(shpB, off + 8 + 36);
                records.Add(new ShpRecordInfo(i, rtype, pts));
            }
            if (errors.Count > 0) return new ShpMapResult(errors, losses, inventory, fields, records, "", "", "", "");
            if (records.Count != recCount)
                losses.Add(new ShpLoss("COUNT_MISMATCH", $"SHP {records.Count} ≠ DBF {recCount} — 파일셋 불완전/모호성 명시."));
        }

        var previewRows = new List<string>();
        for (int r = 0; r < Math.Min(recCount, 10); r++)
        {
            int start = headerLen + r * recLen;
            if (start + recLen > dbfBytes.Length) { losses.Add(new ShpLoss("DBF_TRUNCATED", $"레코드 {r} 범위 밖 — 명시.")); break; }
            var vals = fields.Select(f => enc.GetString(dbfBytes, start + f.Offset, f.Length).TrimEnd('\0', ' '));
            previewRows.Add($"[{r}] " + string.Join(" | ", vals));
        }
        string preview = $"모드={req.WorkMode} codec={req.Codec} CRS={req.Crs} shapeType={shapeType}\n"
            + $"DBF 레코드 {recCount} · 필드 {fields.Count}\n" + string.Join("\n", previewRows);

        if (req.Operation == ShpOperation.Query)
            return new ShpMapResult(Array.Empty<string>(), losses, inventory, fields, records, preview, "", "", "");

        if (req.Operation == ShpOperation.EditDraft)
        {
            if (string.IsNullOrWhiteSpace(req.DraftDir)) return Fail(new List<string> { "EDIT_DRAFT — 사본 디렉터리 명시 필수." });
            if (req.Edits.Count == 0) return Fail(new List<string> { "편집 0건 — NOT_APPLIED." });
            foreach (var ed in req.Edits)
            {
                if (ed.RecordIndex < 0 || ed.RecordIndex >= recCount) errors.Add($"편집 레코드 범위 밖({ed.RecordIndex}).");
                var f = fields.FirstOrDefault(x => x.Name == ed.FieldName);
                if (f == null) { errors.Add($"편집 필드 부재({ed.FieldName})."); continue; }
                int byteLen = enc.GetByteCount(ed.NewValue);
                if (byteLen > f.Length) errors.Add($"FIELD_OVERFLOW: {ed.FieldName} {byteLen}B > 필드 {f.Length}B — 자동 절삭 금지·거절.");
            }
            if (errors.Count > 0) return new ShpMapResult(errors, losses, inventory, fields, records, preview, "", "", "");
            Directory.CreateDirectory(req.DraftDir);
            var draftFiles = new List<string>();
            foreach (string src in req.WorkMode == ShpWorkMode.FullSet ? new[] { dbf, shp, shx } : new[] { dbf })
            {
                string dst = Path.Combine(req.DraftDir, Path.GetFileName(src));
                if (File.Exists(dst)) return Fail(new List<string> { $"OUTPUT_COLLISION: 사본 '{Path.GetFileName(dst)}' 존재 — 새 사본만(덮어쓰기 금지)." });
                File.Copy(src, dst);
                draftFiles.Add(dst);
            }
            string draftDbf = Path.Combine(req.DraftDir, req.BaseName + ".dbf");
            byte[] draftBytes = File.ReadAllBytes(draftDbf);
            var editLog = new List<string>();
            foreach (var ed in req.Edits)
            {
                var f = fields.First(x => x.Name == ed.FieldName);
                int start = headerLen + ed.RecordIndex * recLen + f.Offset;
                byte[] val = enc.GetBytes(ed.NewValue);
                for (int i = 0; i < f.Length; i++) draftBytes[start + i] = i < val.Length ? val[i] : (byte)' ';
                editLog.Add($"rec={ed.RecordIndex} field={ed.FieldName} value={ed.NewValue}");
            }
            File.WriteAllBytes(draftDbf, draftBytes);
            foreach (var kv in originalHashes)
            {
                string p = Path.Combine(req.SourceDir, kv.Key);
                if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(p)) != kv.Value)
                    return new ShpMapResult(new[] { "EXTERNAL_MODIFIED: 원본 해시 변경 — 부분 효과 보존·자동 rollback 금지." }, losses, inventory, fields, records, preview, "", "", "");
            }
            string manifestPath = Path.Combine(req.DraftDir, req.BaseName + ".draft.manifest.txt");
            if (File.Exists(manifestPath)) return Fail(new List<string> { "OUTPUT_COLLISION: 사본 manifest 존재 — 새 사본만." });
            var sb = new StringBuilder();
            sb.Append("#ShpMap 작업 사본 manifest\n");
            sb.Append("revision=").Append(req.SourceRevision).Append('\n');
            sb.Append("codec=").Append(req.Codec).Append(" crs=").Append(req.Crs).Append('\n');
            foreach (var kv in originalHashes) sb.Append("original|").Append(kv.Key).Append('|').Append(kv.Value).Append('\n');
            foreach (string d in draftFiles) sb.Append("draft|").Append(Path.GetFileName(d)).Append('|').Append(SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(d))).Append('\n');
            foreach (string el in editLog) sb.Append("edit|").Append(el).Append('\n');
            File.WriteAllText(manifestPath, sb.ToString(), new UTF8Encoding(false));
            string receipt = $"DRAFT VERIFIED edits={req.Edits.Count} files={draftFiles.Count} 원본불변(해시일치) 사본전용(게시별도)";
            return new ShpMapResult(Array.Empty<string>(), losses, inventory, fields, records, preview, manifestPath, receipt, "");
        }

        if (string.IsNullOrWhiteSpace(req.DraftDir) || !Directory.Exists(req.DraftDir)) return Fail(new List<string> { "EXPORT — 사본 디렉터리 명시+존재 필수." });
        if (string.IsNullOrWhiteSpace(req.PublishDir)) return Fail(new List<string> { "EXPORT — 게시 디렉터리 명시 필수." });
        string manifest = Path.Combine(req.DraftDir, req.BaseName + ".draft.manifest.txt");
        if (!File.Exists(manifest)) return Fail(new List<string> { "EXPORT — 사본 manifest 부재(EDIT_DRAFT 선행 필수·자동 연쇄 금지)." });
        Directory.CreateDirectory(req.PublishDir);
        var published = new List<string>();
        foreach (string src in Directory.GetFiles(req.DraftDir, req.BaseName + ".*").Where(f => !f.EndsWith(".manifest.txt")))
        {
            string dst = Path.Combine(req.PublishDir, Path.GetFileName(src));
            if (File.Exists(dst))
            {
                if (req.Conflict == null) return Fail(new List<string> { $"OUTPUT_COLLISION: 게시 대상 '{Path.GetFileName(dst)}' 존재 — 명시 선택 필수." });
                if (req.Conflict == TargetConflictPolicy.SeparateName) dst = Separate(dst);
            }
            string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(src));
            File.Copy(src, dst);
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(dst)) != hash)
                return new ShpMapResult(new[] { "ROUNDTRIP_ERROR: 게시 readback 해시 불일치 — 부분 효과 보존·자동 재시도 금지." }, losses, inventory, fields, records, preview, manifest, "", "");
            published.Add(Path.GetFileName(dst));
        }
        foreach (var kv in originalHashes)
        {
            string p = Path.Combine(req.SourceDir, kv.Key);
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(p)) != kv.Value)
                return new ShpMapResult(new[] { "EXTERNAL_MODIFIED: 원본 해시 변경 — 부분 효과 보존." }, losses, inventory, fields, records, preview, manifest, "", "");
        }
        string pubReceipt = $"PUBLISH VERIFIED files={published.Count} readback해시일치 원본불변 [{string.Join(",", published)}]";
        return new ShpMapResult(Array.Empty<string>(), losses, inventory, fields, records, preview, manifest, "", pubReceipt);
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