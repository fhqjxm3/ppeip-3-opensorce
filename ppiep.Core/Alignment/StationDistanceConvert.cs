using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SdDirection { DistanceToStation, StationToDistance }
public enum SdInputSemantics { Exact, Rounded }
public enum SdLossPolicy { Report, Reject }
public enum SdMode { Query, Edit }

public sealed record SdEquation(decimal PhysicalD, decimal StationS, string Label);

public sealed record SdRequest(
    string Revision,
    SdMode Mode,
    SdDirection Direction,
    string InputRaw,
    SdInputSemantics Semantics,
    decimal BaseStation,
    decimal BaseB,
    int Digits,
    ScRounding Rounding,
    decimal UnitFactor,
    IReadOnlyList<SdEquation> Equations,
    SdLossPolicy LossPolicy,
    string OutputCellRef,
    string HintSegmentId,
    string HintRevision,
    string SourceCellRaw,
    string SourceCellFormula,
    string SourceCellFormat);

public sealed record SdCandidate(string OccurrenceId, decimal PointOrLow, decimal PointOrHigh, bool IsInterval, string Label);

public sealed record SdResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    string DisplayOutput,
    decimal? RawChainage,
    decimal? PhysicalDistance,
    IReadOnlyList<SdCandidate> Candidates,
    decimal QuantizationLoss,
    bool RoundTripOk,
    bool Ambiguous,
    string Provenance,
    string Receipt);

public static class SdConvertEngine
{
    private static string F(decimal v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    public static SdResult Run(SdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE_REVISION: revision 명시 필수.");
        if (req.BaseB <= 0) errors.Add("FORMAT_UNKNOWN: base B>0 명시(문법 프로필).");
        if (req.Digits < 0 || req.Digits > 10) errors.Add("FORMAT_UNKNOWN: 자릿수 0~10 명시.");
        if (req.UnitFactor <= 0) errors.Add("INVALID_FORMAT: 단위 환산 인자 양수 명시(기본값 없음).");
        if (string.IsNullOrWhiteSpace(req.InputRaw)) errors.Add("INVALID_FORMAT: 입력 값 명시.");
        if (req.Mode == SdMode.Edit && string.IsNullOrWhiteSpace(req.OutputCellRef))
            errors.Add("INVALID_FORMAT: EDIT 명시 출력 셀 필수(표시 문자열만으로 쓰기 금지).");
        var eqs = (req.Equations ?? Array.Empty<SdEquation>()).OrderBy(e => e.PhysicalD).ToList();
        if (eqs.Select(e => e.PhysicalD).Distinct().Count() != eqs.Count)
            errors.Add("INVALID_FORMAT: equation 물리거리 중복.");
        if (errors.Count > 0) return Empty(steps, errors);

        bool hintVerified = !string.IsNullOrEmpty(req.HintSegmentId) && req.HintRevision == req.Revision;
        if (!string.IsNullOrEmpty(req.HintSegmentId) && !hintVerified)
            steps.Add("HINT_IGNORED: hint revision 미검증 — 필터 미적용(기록).");

        if (req.Direction == SdDirection.DistanceToStation)
            return Forward(req, eqs, steps, errors, hintVerified);
        return Reverse(req, eqs, steps, errors, hintVerified);
    }

    private static SdResult Forward(SdRequest req, List<SdEquation> eqs, List<string> steps, List<string> errors, bool hintVerified)
    {
        if (!decimal.TryParse(req.InputRaw.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal dInput))
        { errors.Add("INVALID_FORMAT: 거리 수치 파싱 실패(locale 암묵 폴백 금지)."); return Empty(steps, errors); }
        decimal d = dInput * req.UnitFactor;

        decimal rawS;
        string label = "BASE";
        var boundaryLabels = new List<string>();
        if (eqs.Count == 0) rawS = req.BaseStation + d;
        else
        {
            if (d < eqs[0].PhysicalD) { errors.Add("OUT_OF_RANGE: 거리가 첫 equation 이전(외삽 금지)."); return Empty(steps, errors); }
            int idx = 0;
            for (int i = 0; i < eqs.Count; i++) if (d >= eqs[i].PhysicalD) idx = i;
            rawS = eqs[idx].StationS + (d - eqs[idx].PhysicalD);
            label = eqs[idx].Label;
            for (int i = 1; i < eqs.Count; i++)
                if (d == eqs[i].PhysicalD) { boundaryLabels.Add(eqs[i - 1].Label + "(back)"); boundaryLabels.Add(eqs[i].Label + "(ahead)"); }
        }

        string display = StationCreateEngine.FormatStation(rawS, req.BaseB, req.Digits, req.Rounding, true);
        decimal displayed = ParseStationValue(display, req.BaseB);
        decimal loss = Math.Abs(rawS - displayed);
        bool roundTrip = loss == 0m;
        if (loss > 0 && req.LossPolicy == SdLossPolicy.Reject)
            errors.Add($"PRECISION_LOSS: 양자화 손실 {F(loss)} — Reject 정책 거절(원시 보존).");
        if (errors.Count > 0) return Empty(steps, errors);

        var candidates = boundaryLabels.Count > 0
            ? boundaryLabels.Select((l, i) => new SdCandidate($"occ-{i}", d, d, false, l)).ToList()
            : new List<SdCandidate> { new("occ-0", d, d, false, label) };
        bool ambiguous = boundaryLabels.Count > 1;
        if (hintVerified) candidates = candidates.Where(c => c.Label.Contains(req.HintSegmentId)).ToList();

        steps.Add($"forward: d={F(d)}(unit×{F(req.UnitFactor)}) → raw s={F(rawS)} → 표시 '{display}' · 손실 {F(loss)} · round_trip={roundTrip}.");
        steps.Add($"equation {(eqs.Count == 0 ? "단순 기준 station" : eqs.Count + "구간")} · 경계 occurrence {boundaryLabels.Count} · 후보 {candidates.Count}{(ambiguous ? " (AMBIGUOUS — 임의 선택 금지)" : "")}.");

        return new SdResult(steps, errors, display, rawS, d, candidates, loss, roundTrip, ambiguous,
            BuildProvenance(req, display, rawS, d, loss, candidates), BuildReceipt(req, display, rawS, loss, roundTrip, candidates.Count, ambiguous));
    }

    private static SdResult Reverse(SdRequest req, List<SdEquation> eqs, List<string> steps, List<string> errors, bool hintVerified)
    {
        string s = req.InputRaw.Trim();
        bool neg = false;
        if (s.StartsWith("-")) { neg = true; s = s.Substring(1); }
        var parts = s.Split('+');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0
            || !parts[0].All(char.IsDigit) || !parts[1].All(c => char.IsDigit(c) || c == '.'))
        { errors.Add("INVALID_FORMAT: strict 문법 위반([-]q+r 전체 문자열·구분자/부호 검증)."); return Empty(steps, errors); }
        if (!decimal.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal q)
            || !decimal.TryParse(parts[1], NumberStyles.Number, CultureInfo.InvariantCulture, out decimal r))
        { errors.Add("INVALID_FORMAT: q/r 수치 파싱 실패."); return Empty(steps, errors); }
        if (r < 0 || r >= req.BaseB) { errors.Add("INVALID_FORMAT: 잔여값 범위 위반 r∈[0,B)."); return Empty(steps, errors); }
        decimal parsed = (neg ? -1 : 1) * (q * req.BaseB + r);

        decimal half = req.Semantics == SdInputSemantics.Rounded
            ? 0.5m * (decimal)Math.Pow(10, -req.Digits) : 0m;
        decimal sLow = parsed - half, sHigh = parsed + half;
        var candidates = new List<SdCandidate>();
        if (eqs.Count == 0)
        {
            decimal dLow = (sLow - req.BaseStation) / req.UnitFactor;
            decimal dHigh = (sHigh - req.BaseStation) / req.UnitFactor;
            candidates.Add(new SdCandidate("occ-base", dLow, dHigh, req.Semantics == SdInputSemantics.Rounded, "BASE"));
        }
        else
        {
            for (int i = 0; i < eqs.Count; i++)
            {
                decimal lo = eqs[i].PhysicalD;
                decimal hi = i + 1 < eqs.Count ? eqs[i + 1].PhysicalD : decimal.MaxValue;
                decimal sLo = eqs[i].StationS;
                decimal sHi = i + 1 < eqs.Count ? eqs[i].StationS + (hi - lo) : decimal.MaxValue;
                bool overlaps = req.Semantics == SdInputSemantics.Exact
                    ? (sLow >= sLo && sLow <= sHi)
                    : (sLow <= sHi && sHigh >= sLo);
                if (!overlaps) continue;
                decimal iLow = Math.Max(sLow, sLo), iHigh = Math.Min(sHigh, sHi);
                decimal dLow = eqs[i].PhysicalD + (iLow - sLo);
                decimal dHigh = eqs[i].PhysicalD + (iHigh - sLo);
                candidates.Add(new SdCandidate($"occ-{eqs[i].Label}", dLow / req.UnitFactor, dHigh / req.UnitFactor,
                    req.Semantics == SdInputSemantics.Rounded, eqs[i].Label));
            }
        }
        if (hintVerified) candidates = candidates.Where(c => c.Label == req.HintSegmentId).ToList();
        if (candidates.Count == 0) { errors.Add("AMBIGUOUS_STATION: 유효 후보 없음(구간 밖·임의 선택 금지)."); return Empty(steps, errors); }
        bool ambiguous = candidates.Count > 1;

        steps.Add($"reverse: '{req.InputRaw}' → parsed s={F(parsed)} · 의미={req.Semantics}{(half > 0 ? $" ±{F(half)}" : "")} · 후보 {candidates.Count}{(ambiguous ? " (AMBIGUOUS_STATION — 전부 보고·임의 선택 금지)" : "")}.");
        foreach (var c in candidates)
            steps.Add($"  후보 {c.OccurrenceId}({c.Label}): {(c.IsInterval ? $"[{F(c.PointOrLow)}, {F(c.PointOrHigh)}]" : F(c.PointOrLow))}");

        return new SdResult(steps, errors, req.InputRaw.Trim(), parsed, ambiguous ? null : candidates[0].PointOrLow,
            candidates, 0m, true, ambiguous,
            BuildProvenance(req, req.InputRaw.Trim(), parsed, null, 0m, candidates), BuildReceipt(req, req.InputRaw.Trim(), parsed, 0m, true, candidates.Count, ambiguous));
    }

        public static decimal ParseStationValue(string display, decimal baseB)
    {
        bool neg = display.StartsWith("-");
        string s = neg ? display.Substring(1) : display;
        var parts = s.Split('+');
        decimal q = decimal.Parse(parts[0], CultureInfo.InvariantCulture);
        decimal r = decimal.Parse(parts[1], CultureInfo.InvariantCulture);
        return (neg ? -1 : 1) * (q * baseB + r);
    }

    private static string BuildProvenance(SdRequest req, string output, decimal? rawS, decimal? d, decimal loss, IReadOnlyList<SdCandidate> candidates)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-087 측점거리변환 PROVENANCE]");
        sb.AppendLine($"revision={req.Revision} mode={req.Mode} direction={req.Direction} semantics={req.Semantics}");
        sb.AppendLine($"input_raw={req.InputRaw} base_station={F(req.BaseStation)} base={F(req.BaseB)} digits={req.Digits} rounding={req.Rounding} unit_factor={F(req.UnitFactor)}");
        sb.AppendLine($"output={output} raw_chainage={(rawS.HasValue ? F(rawS.Value) : "NULL")} physical={(d.HasValue ? F(d.Value) : "NULL")}");
        sb.AppendLine($"quantization_loss={F(loss)} loss_policy={req.LossPolicy}");
        foreach (var c in candidates) sb.AppendLine($"candidate {c.OccurrenceId}({c.Label}): {(c.IsInterval ? $"[{F(c.PointOrLow)},{F(c.PointOrHigh)}]" : F(c.PointOrLow))}");
        sb.AppendLine($"source_cell_raw={req.SourceCellRaw} formula={req.SourceCellFormula} format={req.SourceCellFormat} (보존)");
        sb.AppendLine($"output_cell={req.OutputCellRef} (명시 위치만)");
        sb.AppendLine("raw_distance_immutable=TRUE (표시 반올림이 원본 변경 금지)");
        sb.AppendLine("station_equation_preserved=TRUE");
        sb.AppendLine("formatted_string_alone_write=FORBIDDEN");
        sb.AppendLine("g353_same_feature=COMMON_CANDIDATE_NOT_CONFIRMED (동일 기능 확정 금지)");
        return sb.ToString();
    }

    private static SdResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족.");
        return new SdResult(steps, errors, "", null, null, Array.Empty<SdCandidate>(), 0m, false, false, "", "result=REFUSED");
    }

    private static string BuildReceipt(SdRequest req, string output, decimal? rawS, decimal loss, bool roundTrip, int candidates, bool ambiguous)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-087 측점거리변환 RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"direction={req.Direction}");
        sb.AppendLine($"semantics={req.Semantics} (명시 선택)");
        sb.AppendLine($"output={output}");
        sb.AppendLine($"raw_chainage={(rawS.HasValue ? F(rawS.Value) : "NULL")}");
        sb.AppendLine($"quantization_loss={F(loss)}");
        sb.AppendLine($"round_trip_display_precision={roundTrip}");
        sb.AppendLine($"candidates={candidates}");
        sb.AppendLine($"ambiguous={(ambiguous ? "AMBIGUOUS_STATION" : "NONE")}");
        sb.AppendLine($"unit_factor={F(req.UnitFactor)} (명시)");
        sb.AppendLine("strict_grammar=TRUE (locale 폴백 금지)");
        sb.AppendLine("hint_filter=VERIFIED_REVISION_ONLY");
        sb.AppendLine("raw_and_equation_preserved=TRUE");
        sb.AppendLine("explicit_output_only=TRUE");
        sb.AppendLine("source_cell_immutable=TRUE");
        sb.AppendLine("g353_relation=COMMON_CANDIDATE_NOT_CONFIRMED");
        return sb.ToString();
    }
}