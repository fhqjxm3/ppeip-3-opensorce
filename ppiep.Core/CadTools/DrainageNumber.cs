using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum DbnPoolScope { GLOBAL, SHEET, NAMED_SCOPE }
public enum DbnReservationState { RESERVED, RELEASED, PLANNED_COMMIT }

public sealed record DbnAsset(string StableId, string ScopeKey, DbnPoint3? PlacePoint, int? RequestedNumber);
public sealed record DbnPoint3(double X, double Y, double Z);
public sealed record DbnPriorReservation(string Token, string StableId, int Number);
public sealed record DbnBlockDefinition(string Name, string DefinitionHash, bool SharedDefinition);

public sealed record DbnRequest(
    string ExpectedRevision, string ActualRevision,
    IReadOnlyList<DbnAsset> Assets, IReadOnlyList<int> ExistingDisplayNumbers,
    DbnPoolScope Scope, string NamedScope, int StartNumber, int Increment, string Prefix,
    DbnBlockDefinition Block, string AllocationToken, string RetryKey,
    IReadOnlyList<DbnPriorReservation> PriorReservations, bool ModifiesSharedDefinition);

public sealed record DbnAllocation(string StableId, int DisplayNumber, string DisplayText, DbnReservationState State, string Note);
public sealed record DbnPlacement(string StableId, DbnPoint3 Point, string BlockName, string BlockHash);

public sealed record DbnResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<DbnAllocation> Allocations,
    IReadOnlyList<DbnPlacement> Placements, bool IsRetry, string AllocationToken, string RetryKey,
    int ReleasedCount, bool DisplayNotStableId, bool SharedDefinitionUnmodified,
    string Manifest, string Provenance, string Receipt);

public static class DrainageNumberEngine
{
    public static DbnResult Run(DbnRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var allocs = new List<DbnAllocation>();
        var placements = new List<DbnPlacement>();
        var assets = req.Assets ?? new List<DbnAsset>();
        var existing = req.ExistingDisplayNumbers ?? new List<int>();
        var priors = req.PriorReservations ?? new List<DbnPriorReservation>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_DRAWING: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.AllocationToken)) errors.Add("CREATE_FAILED: allocation token 없음 — 예약/커밋 추적 불가.");
        if (string.IsNullOrWhiteSpace(req.RetryKey)) errors.Add("CREATE_FAILED: retry key 없음 — retry와 신규 할당 구분 불가.");
        if (assets.Count == 0) errors.Add("CREATE_FAILED: 대상 배수설비 없음.");
        var block = req.Block ?? new DbnBlockDefinition("", "", false);
        if (string.IsNullOrWhiteSpace(block.Name)) errors.Add("CREATE_FAILED: 번호 블록 정의 미지정.");
        if (req.ModifiesSharedDefinition && block.SharedDefinition)
            errors.Add("CREATE_FAILED: shared block 정의 수정 요청 — 공유 정의는 수정 금지(SHARED_DEFINITION_UNMODIFIED 유지).");
        if (req.Increment <= 0) errors.Add("CREATE_FAILED: 번호 증가폭은 양수여야 함.");
        var dupStable = assets.GroupBy(a => a.StableId).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dupStable.Count > 0) errors.Add("DUPLICATE_NUMBER: 자산 stable ID 중복(" + string.Join(",", dupStable.Take(3)) + ") — 대상 identity 불명.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·token/retry key·블록 정의·자산 identity 확인).");
            return new DbnResult(steps, errors, allocs, placements, false, req.AllocationToken ?? "", req.RetryKey ?? "",
                0, true, true, "", "result=REFUSED no_change=TRUE", "");
        }

        var myPriors = priors.Where(p => p.Token == req.AllocationToken).ToList();
        bool isRetry = myPriors.Count > 0;
        var otherReserved = new HashSet<int>(priors.Where(p => p.Token != req.AllocationToken).Select(p => p.Number));

        var used = new HashSet<int>(existing);
        foreach (var r in otherReserved) used.Add(r);
        var allocated = new HashSet<int>();
        int next = req.StartNumber;

        foreach (var a in assets)
        {
            int number;
            string note = "";
            if (isRetry && myPriors.Any(p => p.StableId == a.StableId))
            {
                number = myPriors.First(p => p.StableId == a.StableId).Number;
                note = "RETRY_RECONCILED(기존 예약 번호 재사용, 신규 할당 아님)";
            }
            else if (a.RequestedNumber.HasValue)
            {
                number = a.RequestedNumber.Value;
                if (used.Contains(number))
                {
                    errors.Add($"DUPLICATE_NUMBER: 요청 번호 {number} 이미 사용/예약됨(자산 '{a.StableId}') — 자동 변경 금지.");
                    allocs.Add(new DbnAllocation(a.StableId, number, "", DbnReservationState.RELEASED, "DUPLICATE_NUMBER"));
                    continue;
                }
                note = "EXPLICIT_REQUESTED";
            }
            else
            {
                while (used.Contains(next)) next += req.Increment;
                number = next;
                next += req.Increment;
                note = "POOL_ALLOCATED";
            }
            used.Add(number);
            allocated.Add(number);

            bool placed = a.PlacePoint != null
                && !double.IsNaN(a.PlacePoint.X) && !double.IsNaN(a.PlacePoint.Y);
            if (!placed)
            {
                errors.Add($"PLACEMENT_FAILED: 자산 '{a.StableId}' 배치점 불명 — 예약 {number} release.");
                allocs.Add(new DbnAllocation(a.StableId, number, "", DbnReservationState.RELEASED, "PLACEMENT_FAILED"));
                used.Remove(number);
                allocated.Remove(number);
                continue;
            }

            string display = (req.Prefix ?? "") + number.ToString(CultureInfo.InvariantCulture);
            allocs.Add(new DbnAllocation(a.StableId, number, display, DbnReservationState.PLANNED_COMMIT, note));
            placements.Add(new DbnPlacement(a.StableId, a.PlacePoint!, block.Name, block.DefinitionHash));
        }

        int released = allocs.Count(x => x.State == DbnReservationState.RELEASED);
        int planned = allocs.Count(x => x.State == DbnReservationState.PLANNED_COMMIT);

        steps.Add($"배수설비번호(CREATE) · scope {req.Scope}{(req.Scope == DbnPoolScope.NAMED_SCOPE ? ":" + req.NamedScope : "")} · start {req.StartNumber} · inc {req.Increment} · 자산 {assets.Count}.");
        steps.Add($"예약→커밋 계획: planned {planned} · released {released} · retry {isRetry} · 블록 '{block.Name}'({block.DefinitionHash}).");
        steps.Add("표시번호는 stable asset ID와 분리(별도 필드) · 기존 번호 중복 금지 · 실패는 release(예약 유지 금지).");
        steps.Add("shared block 정의는 수정하지 않음(정의 hash 그대로 사용) · 생성 receipt 성공으로만 commit(현재 계획 단계).");

        var prov = new StringBuilder();
        prov.AppendLine("[G-112 배수설비번호 PROVENANCE]");
        prov.AppendLine("display_number_not_stable_asset_id=TRUE");
        prov.AppendLine("reserve_then_commit_or_release=TRUE");
        prov.AppendLine("retry_distinguished_from_new_allocation=TRUE");
        prov.AppendLine("shared_definitions_unmodified=TRUE");
        prov.AppendLine("existing_numbers_never_duplicated=TRUE");
        prov.AppendLine("reuse=TECH-HOST-001");

        var manifest = "[DRAINAGENUMBER MANIFEST]\nscope=" + req.Scope + ":" + (req.NamedScope ?? "") +
            "\nstart=" + req.StartNumber + "\nincrement=" + req.Increment + "\nprefix=" + (req.Prefix ?? "") +
            "\nassets=" + assets.Count + "\nplanned=" + planned + "\nreleased=" + released +
            "\nretry=" + isRetry + "\ntoken=" + req.AllocationToken + "\nretry_key=" + req.RetryKey +
            "\nblock=" + block.Name + "#" + block.DefinitionHash;

        var receipt = "[G-112 배수설비번호 RECEIPT]\nreserved=" + (planned + released) + "\nplanned_commit=" + planned +
            "\nreleased=" + released + "\nallocation_token=" + req.AllocationToken + "\nretry_key=" + req.RetryKey +
            "\nwrite_scope=NUMBER_ASSIGNMENT_AND_NEW_BLOCK_INSTANCES_ONLY\nshared_definition_unmodified=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=RECEIPT_SUCCESS_THEN_COMMIT";

        return new DbnResult(steps, errors, allocs, placements, isRetry, req.AllocationToken, req.RetryKey,
            released, true, true, manifest, prov.ToString(), receipt);
    }
}