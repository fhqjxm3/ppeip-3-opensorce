using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public sealed record LandDatasetContext(
    string Epoch, string CrsToken, string Source, string Representation);

public sealed record LandQueryPolicy(string PolicyToken, string FilterToken);

public sealed record LandDisplayStyle(string Layer, string ColorToken, string AddressToken);

public sealed record LandOptionsProfile(
    string ProfileId, string SchemaVersion,
    LandDatasetContext Dataset, LandQueryPolicy Query, LandDisplayStyle Display);

public sealed record LandRequestSnapshot(string RequestId, string ProfileRevision, string CreatedUtc);

public sealed record LandDraftResult(
    IReadOnlyList<string> Errors, IReadOnlyList<string> Unverified, string Receipt);

public static class LandOptionsEngine
{
        public static LandDraftResult Draft(LandOptionsProfile p)
    {
        var errors = new List<string>();
        var unverified = new List<string>();
        if (string.IsNullOrWhiteSpace(p.ProfileId)) errors.Add("UNKNOWN_SETTING: profile_id 명시 필수.");
        if (string.IsNullOrWhiteSpace(p.SchemaVersion)) errors.Add("UNKNOWN_SETTING: schema_version 명시 필수.");
        if (string.IsNullOrWhiteSpace(p.Dataset.Epoch)) errors.Add("UNKNOWN_SETTING: dataset epoch 명시 필수(출처 보존).");
        if (string.IsNullOrWhiteSpace(p.Dataset.CrsToken)) errors.Add("UNKNOWN_SETTING: CRS 토큰 명시 필수.");
        else unverified.Add($"UNVERIFIED_CRS: '{p.Dataset.CrsToken}' 원문 보존 — 변환·추론 경로 부재(측량 검증 별개).");
        if (string.IsNullOrWhiteSpace(p.Dataset.Source)) errors.Add("UNKNOWN_SETTING: dataset source 명시 필수.");
        else unverified.Add($"UNVERIFIED_SOURCE: '{p.Dataset.Source}' 업무 기준 미확정 표시(계산 사용 금지).");
        if (string.IsNullOrWhiteSpace(p.Dataset.Representation)) errors.Add("UNKNOWN_SETTING: 표현 토큰 명시 필수.");
        if (string.IsNullOrWhiteSpace(p.Query.PolicyToken)) errors.Add("UNKNOWN_SETTING: query policy 토큰 명시 필수.");
        if (string.IsNullOrWhiteSpace(p.Query.FilterToken)) errors.Add("UNKNOWN_SETTING: query filter 토큰 명시 필수.");
        if (string.IsNullOrWhiteSpace(p.Display.Layer)) errors.Add("UNKNOWN_SETTING: 레이어 명시 필수.");
        if (string.IsNullOrWhiteSpace(p.Display.ColorToken)) errors.Add("UNKNOWN_SETTING: 색상 토큰 명시 필수.");
        if (string.IsNullOrWhiteSpace(p.Display.AddressToken)) errors.Add("UNKNOWN_SETTING: 주소 토큰 명시 필수.");
        string receipt = $"EDIT_DRAFT|profile={p.ProfileId}|schema={p.SchemaVersion}|무쓰기|소급변환경로부재|unverified={unverified.Count}";
        return new LandDraftResult(errors, unverified, receipt);
    }

        public static string Save(LandOptionsProfile p, string storePath, string expectedRevision)
    {
        var draft = Draft(p);
        if (draft.Errors.Count > 0)
            return "SAVE_REJECTED: draft 검증 실패 — " + string.Join(" / ", draft.Errors);
        var revisions = new List<Dictionary<string, object?>>();
        if (File.Exists(storePath))
        {
            var existing = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(File.ReadAllText(storePath));
            if (existing != null && existing.TryGetValue("revisions", out var rv) && rv is System.Text.Json.JsonElement arr)
                foreach (var el in arr.EnumerateArray())
                    revisions.Add(System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(el.GetRawText())!);
            string latest = revisions.Count > 0 ? revisions[revisions.Count - 1]["revision"]?.ToString() ?? "" : "";
            string newRev = p.ProfileId + "-r" + (revisions.Count + 1);
            if (revisions.Any(r => r["revision"]?.ToString() == newRev))
                return "SAVE_IDEMPOTENT: 동일 revision 존재 — 무변경.";
            if (!string.Equals(latest, expectedRevision, StringComparison.Ordinal))
                return $"STALE_SETTING: 저장소 최신 '{latest}' ≠ 기대 '{expectedRevision}' — 거절.";
            revisions.Add(BuildRevision(p, newRev, draft.Unverified));
            WBlockBatchEngine.AtomicWrite(storePath, Encoding.UTF8.GetBytes(SerializeStore(revisions)));
            string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(storePath));
            return $"SAVE_OK|revision={newRev}|이전보존|신규요청부터적용|readback sha256={hash.Substring(0, 16)}";
        }
        string firstRev = p.ProfileId + "-r1";
        revisions.Add(BuildRevision(p, firstRev, draft.Unverified));
        WBlockBatchEngine.AtomicWrite(storePath, Encoding.UTF8.GetBytes(SerializeStore(revisions)));
        string hash2 = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(storePath));
        return $"SAVE_OK|revision={firstRev}|최초|신규요청부터적용|readback sha256={hash2.Substring(0, 16)}";
    }

        public static LandRequestSnapshot StampNewRequest(string requestId, string profileRevision)
    {
        if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(profileRevision))
            throw new InvalidDataException("UNKNOWN_SETTING: 신규 요청 ID·profile revision 명시 필수.");
        return new LandRequestSnapshot(requestId, profileRevision, DateTime.UtcNow.ToString("O"));
    }

    private static Dictionary<string, object?> BuildRevision(LandOptionsProfile p, string rev, IReadOnlyList<string> unverified)
        => new()
        {
            ["revision"] = rev,
            ["profileId"] = p.ProfileId,
            ["schemaVersion"] = p.SchemaVersion,
            ["dataset"] = new Dictionary<string, object?>
            {
                ["epoch"] = p.Dataset.Epoch, ["crs"] = p.Dataset.CrsToken,
                ["source"] = p.Dataset.Source, ["representation"] = p.Dataset.Representation,
            },
            ["queryPolicy"] = new Dictionary<string, object?>
            {
                ["policy"] = p.Query.PolicyToken, ["filter"] = p.Query.FilterToken,
            },
            ["display"] = new Dictionary<string, object?>
            {
                ["layer"] = p.Display.Layer, ["color"] = p.Display.ColorToken, ["address"] = p.Display.AddressToken,
            },
            ["unverified"] = unverified,
            ["note"] = "신규 요청부터 적용 — 기존 도면/데이터 소급 변환 금지(경로 부재)",
        };

    private static string SerializeStore(List<Dictionary<string, object?>> revisions)
        => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.land-options-store.v1",
            ["revisions"] = revisions,
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
}