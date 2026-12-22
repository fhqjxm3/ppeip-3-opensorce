using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SdcRawType { Text, Numeric, Formula, Date, Error, Blank }
public enum SdcDirection { StationToNumber, NumberToStation }

public sealed record SdcCellSnapshot(
    string Address, string RawValue, SdcRawType RawType, string Formula, bool HasCache,
    string CacheValue, string Format);

public sealed record SdcRequest(
    string Revision,
    SdMode Mode,
    SdcDirection Direction,
    SdcCellSnapshot Cell,
    decimal BaseStation,
    decimal BaseB,
    int Digits,
    ScRounding Rounding,
    decimal UnitFactor,
    string GrammarProfile,
    bool NormalizeNegativeZero,
    bool AcceptTextNumeric,
    SdLossPolicy LossPolicy,
    string OutputAddress);

public sealed record SdcResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    string TypedOutput,
    bool OutputIsNumeric,
    decimal? NumericValue,
    decimal QuantizationLoss,
    string DefaultOutputColumn,
    SdResult CoreConversion,
    string Provenance,
    string Receipt);

public static class SdCellConvertEngine
{
    private static string F(decimal v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    public static string ColumnOf(string address)
    {
        var sb = new StringBuilder();
        foreach (char ch in address) { if (char.IsLetter(ch)) sb.Append(char.ToUpperInvariant(ch)); else break; }
        return sb.ToString();
    }

    public static string NextColumn(string col)
    {
        int n = 0;
        foreach (char ch in col) n = n * 26 + (ch - 'A' + 1);
        n++;
        var sb = new StringBuilder();
        while (n > 0) { n--; sb.Insert(0, (char)('A' + n % 26)); n /= 26; }
        return sb.ToString();
    }

    public static SdcResult Run(SdcRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE_REVISION: revision 명시 필수.");
        if (req.Cell == null || string.IsNullOrWhiteSpace(req.Cell.Address)) errors.Add("CELL_REQUIRED: 셀 snapshot(address) 명시.");
        if (req.BaseB <= 0) errors.Add("INVALID_REMAINDER: base B>0 명시(문법 프로필).");
        if (req.Digits < 0 || req.Digits > 10) errors.Add("INVALID_REMAINDER: 자릿수 0~10 명시.");
        if (req.UnitFactor <= 0) errors.Add("INVALID_REMAINDER: 단위 인자 양수 명시.");
        if (string.IsNullOrWhiteSpace(req.GrammarProfile)) errors.Add("INVALID_REMAINDER: grammar 프로필 명시(예: [-]q+r).");
        if (req.Mode == SdMode.Edit && string.IsNullOrWhiteSpace(req.OutputAddress))
            errors.Add("INVALID_REMAINDER: EDIT 명시 출력 셀 필수(output column 기본은 후보만).");
        if (errors.Count > 0) return Empty(steps, errors, req);
        var cell = req.Cell!;

        string inputValue;
        bool textNumericCandidate = false;
        if (cell.RawType == SdcRawType.Formula)
        {
            if (!cell.HasCache) { errors.Add("FORMULA_CACHE_UNKNOWN: 수식 캐시 부재 — 평가/추정 금지(거절)."); return Empty(steps, errors, req); }
            inputValue = cell.CacheValue;
            steps.Add("수식 셀: 캐시 값만 사용(수식 평가/변경 금지·원시 formula 보존).");
        }
        else if (cell.RawType == SdcRawType.Error || cell.RawType == SdcRawType.Blank || cell.RawType == SdcRawType.Date)
        { errors.Add($"TYPE_MISMATCH: {cell.RawType} 셀은 변환 불가(원시 보존·거절)."); return Empty(steps, errors, req); }
        else inputValue = cell.RawValue;

        if (req.Direction == SdcDirection.StationToNumber)
        {
            if (cell.RawType == SdcRawType.Numeric)
            { errors.Add("NUMERIC_TYPE_MISMATCH: station은 text 직렬화만(수치 셀 거절)."); return Empty(steps, errors, req); }
        }
        else
        {
            if (cell.RawType == SdcRawType.Text)
            {
                if (!req.AcceptTextNumeric)
                { errors.Add("TEXT_NUMERIC_CANDIDATE: 문자형 수치 거리 — 명시 수용 정책 부재(거절)."); return Empty(steps, errors, req); }
                textNumericCandidate = true;
                steps.Add("TEXT_NUMERIC_CANDIDATE: 문자형 수치 거리 명시 수용(후보 기록).");
            }
        }

        var coreReq = new SdRequest(req.Revision, SdMode.Query,
            req.Direction == SdcDirection.StationToNumber ? SdDirection.StationToDistance : SdDirection.DistanceToStation,
            inputValue, SdInputSemantics.Exact, req.BaseStation, req.BaseB, req.Digits, req.Rounding, req.UnitFactor,
            Array.Empty<SdEquation>(), req.LossPolicy, "", "", "", cell.RawValue, cell.Formula, cell.Format);
        var core = SdConvertEngine.Run(coreReq);
        var mappedErrors = core.Errors.Select(e =>
            e.Contains("INVALID_FORMAT") ? e.Replace("INVALID_FORMAT", "INVALID_REMAINDER") : e).ToList();
        if (mappedErrors.Count > 0)
        { errors.AddRange(mappedErrors); return Empty(steps, errors, req, core); }

        bool numericOut = req.Direction == SdcDirection.StationToNumber;
        decimal? numVal = numericOut ? core.PhysicalDistance : null;
        string typed = numericOut ? (numVal.HasValue ? F(numVal.Value) : "") : core.DisplayOutput;
        if (!numericOut && !req.NormalizeNegativeZero && core.RawChainage.HasValue && core.RawChainage.Value < 0
            && typed.StartsWith("0+0") && !typed.StartsWith("-"))
            typed = "-" + typed;
        string defaultCol = NextColumn(ColumnOf(cell.Address));

        steps.Add($"셀 {cell.Address}({cell.RawType}) → {(numericOut ? "numeric" : "text")} '{typed}' · 손실 {F(core.QuantizationLoss)} · 기본 출력 열 후보 {defaultCol}(명시 출력만 쓰기).");
        steps.Add($"grammar='{req.GrammarProfile}' B={F(req.BaseB)} digits={req.Digits} rounding={req.Rounding} -0정규화={req.NormalizeNegativeZero} · G-087 별도 ID(병합 금지).");

        return new SdcResult(steps, errors, typed, numericOut, numVal, core.QuantizationLoss, defaultCol, core,
            BuildProvenance(req, cell, typed, numericOut, core, defaultCol, textNumericCandidate),
            BuildReceipt(req, cell, typed, numericOut, core, defaultCol));
    }

    private static string BuildProvenance(SdcRequest req, SdcCellSnapshot cell, string typed, bool numericOut, SdResult core, string defaultCol, bool textNumeric)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-353 측점거리변환(셀) PROVENANCE]");
        sb.AppendLine($"revision={req.Revision} mode={req.Mode} direction={req.Direction}");
        sb.AppendLine($"cell_address={cell.Address} raw_type={cell.RawType} raw_value={cell.RawValue}");
        sb.AppendLine($"formula={cell.Formula} cache_present={cell.HasCache} cache={cell.CacheValue} format={cell.Format} (전부 보존)");
        sb.AppendLine($"grammar={req.GrammarProfile} base={F(req.BaseB)} digits={req.Digits} rounding={req.Rounding} unit={F(req.UnitFactor)} neg_zero={req.NormalizeNegativeZero}");
        sb.AppendLine($"typed_output={typed} output_is_numeric={numericOut} quantization_loss={F(core.QuantizationLoss)}");
        sb.AppendLine($"text_numeric_candidate={textNumeric}");
        sb.AppendLine($"default_output_column={defaultCol} (후보만)");
        sb.AppendLine($"output_address={req.OutputAddress} (명시 위치만)");
        sb.AppendLine("raw_preserved=TRUE");
        sb.AppendLine("formula_evaluated=FALSE");
        sb.AppendLine("withdrawn_claim_reused=FALSE (철회 근거 재도입 금지)");
        sb.AppendLine("g087_relation=SEPARATE_ID_NOT_MERGED (동일 기능 병합 금지)");
        return sb.ToString();
    }

    private static SdcResult Empty(List<string> steps, List<string> errors, SdcRequest req, SdResult? core = null)
    {
        steps.Add("거절: 게이트 미충족.");
        string defCol = req.Cell != null && !string.IsNullOrWhiteSpace(req.Cell.Address) ? NextColumn(ColumnOf(req.Cell.Address)) : "";
        return new SdcResult(steps, errors, "", false, null, 0m, defCol,
            core ?? new SdResult(Array.Empty<string>(), Array.Empty<string>(), "", null, null, Array.Empty<SdCandidate>(), 0m, false, false, "", ""),
            "", "result=REFUSED");
    }

    private static string BuildReceipt(SdcRequest req, SdcCellSnapshot cell, string typed, bool numericOut, SdResult core, string defaultCol)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-353 측점거리변환(셀) RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"direction={req.Direction}");
        sb.AppendLine($"cell={cell.Address} raw_type={cell.RawType}");
        sb.AppendLine($"typed_output={typed}");
        sb.AppendLine($"output_is_numeric={numericOut}");
        sb.AppendLine($"quantization_loss={F(core.QuantizationLoss)}");
        sb.AppendLine($"loss_policy={req.LossPolicy}");
        sb.AppendLine($"default_output_column={defaultCol}");
        sb.AppendLine($"output_address={req.OutputAddress}");
        sb.AppendLine($"grammar={req.GrammarProfile} (명시)");
        sb.AppendLine("carry_and_neg_zero_policy=EXPLICIT");
        sb.AppendLine("raw_formula_format_address_preserved=TRUE");
        sb.AppendLine("formula_evaluated=FALSE");
        sb.AppendLine("explicit_output_only=TRUE");
        sb.AppendLine("source_cell_immutable=TRUE");
        sb.AppendLine("withdrawn_claim_reused=FALSE");
        sb.AppendLine("g087_relation=SEPARATE_ID_NOT_MERGED");
        sb.AppendLine("original_product_grammar=UNKNOWN (독립 표기 프로파일)");
        return sb.ToString();
    }
}