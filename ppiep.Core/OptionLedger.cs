using System.Collections.Generic;

namespace ppiep.Core;

public sealed record OptionAlternative(string Key, string Description);

public sealed record LedgerOption(
    string OptionId,
    string Topic,
    IReadOnlyList<OptionAlternative> Alternatives,
    string Constraint,
    string SelectionAuthority,
    string Refs,
    string Status);

public static class OptionLedger
{
    private const string Proposed = "PROPOSED_NOT_ADOPTED";

        public static IReadOnlyList<LedgerOption> Options { get; } = new[]
    {
        new LedgerOption("O01", "cross-resource failure order",
            new[]
            {
                new OptionAlternative("CAD_FIRST", "CAD first"),
                new OptionAlternative("WORKBOOK_FIRST", "workbook first"),
                new OptionAlternative("INDEPENDENT_WHEN_NO_DEPENDENCY", "independent resources when no dependency"),
            },
            "explicit chosen order; retain each receipt; no global atomic promise",
            "USER", "A2-D11;B2-P11;B2-P12", Proposed),
        new LedgerOption("O02", "file publish strategy",
            new[]
            {
                new OptionAlternative("VERIFIED_ATOMIC_REPLACE", "verified atomic replace"),
                new OptionAlternative("VERSIONED_OUTPUT", "versioned output"),
                new OptionAlternative("STAGED_MANIFEST_PUBLICATION", "staged manifest publication"),
            },
            "only supported FS; explicit overwrite intent",
            "USER", "A2-D13;B2-P06", Proposed),
        new LedgerOption("O03", "unknown effect",
            new[]
            {
                new OptionAlternative("RECONCILE_BY_KEY_READBACK", "reconcile by key/readback"),
                new OptionAlternative("MANUAL_EVIDENCE", "manual evidence"),
                new OptionAlternative("RETAIN_UNKNOWN", "retain unknown"),
            },
            "no automatic new effect; no exactly-once promise",
            "USER", "B2-P12", Proposed),
        new LedgerOption("O04", "image detach scope",
            new[]
            {
                new OptionAlternative("INSTANCE_ONLY", "instance only"),
                new OptionAlternative("UNREFERENCED_DEFINITION", "unreferenced definition"),
                new OptionAlternative("EXPLICIT_COMPOSITE_ACTION", "explicit composite action"),
            },
            "external file intent separate",
            "USER", "A2-D02;A2-D13", Proposed),
        new LedgerOption("O05", "Excel edit destination",
            new[]
            {
                new OptionAlternative("IN_PLACE_ELIGIBLE_RANGE", "in-place eligible range"),
                new OptionAlternative("NEW_OUTPUT_COPY", "new output copy"),
            },
            "formula/typed preservation and save receipt",
            "USER", "A2-D11;B2-P05", Proposed),
        new LedgerOption("O06", "provider data",
            new[]
            {
                new OptionAlternative("QUALIFIED_ONLINE_RESPONSE", "qualified online response"),
                new OptionAlternative("IDENTIFIED_LOCAL_CACHE", "identified local cache"),
                new OptionAlternative("NO_RESULT", "no result"),
            },
            "terms and CRS known; provenance mandatory",
            "USER", "A2-D07;B2-P07", Proposed),
        new LedgerOption("O07", "engine execution",
            new[]
            {
                new OptionAlternative("PREPARE_ONLY", "prepare only"),
                new OptionAlternative("EXPLICIT_ENGINE_RUN", "explicit engine run"),
                new OptionAlternative("PARSE_EXISTING_RESULT", "parse existing result"),
            },
            "version/profile frozen and provenance",
            "USER", "A2-D15;A2-D16", Proposed),
        new LedgerOption("O08", "output",
            new[]
            {
                new OptionAlternative("FILE_PUBLISH", "file publish"),
                new OptionAlternative("DEVICE_SUBMIT", "device submit"),
                new OptionAlternative("BOTH_EXPLICITLY_SELECTED", "both explicitly selected"),
            },
            "separate receipts; no automatic resubmit",
            "USER", "A2-D04", Proposed),
        new LedgerOption("O09", "view restore",
            new[]
            {
                new OptionAlternative("RESTORE_CHANGED_FIELDS_IF_UNCHANGED_SINCE", "restore changed fields if unchanged since"),
                new OptionAlternative("REPORT_DIVERGENCE", "report divergence"),
            },
            "do not overwrite later user change",
            "USER", "A2-D04", Proposed),
        new LedgerOption("O10", "recovery",
            new[]
            {
                new OptionAlternative("EXPLICIT_COMPENSATION", "explicit compensation"),
                new OptionAlternative("RETAIN_PARTIAL_OUTPUT", "retain partial output"),
                new OptionAlternative("RESUME_UNAFFECTED_WORK", "resume unaffected work"),
            },
            "preserve receipts; revision guard; no automatic destructive rollback",
            "USER", "B2-P12", Proposed),
        new LedgerOption("O11", "journal retention",
            new[]
            {
                new OptionAlternative("SESSION_ONLY", "session only"),
                new OptionAlternative("DURABLE_WORKSPACE_CONFIGURED_RETENTION", "durable workspace with configured retention"),
            },
            "no claim of restart recovery if session only; protect secrets",
            "USER", "B2-P02;B2-P12", Proposed),
        new LedgerOption("O12", "unsupported host operation",
            new[]
            {
                new OptionAlternative("READ_ONLY_PLAN", "read-only plan"),
                new OptionAlternative("SUPPORTED_ALTERNATE_OUTPUT", "supported alternate output"),
                new OptionAlternative("NOT_APPLIED", "NOT_APPLIED"),
            },
            "never switch targets silently",
            "USER", "B2-P04;B2-P09", Proposed),
    };

        public static LedgerOption? Find(string optionId)
    {
        foreach (var option in Options)
        {
            if (option.OptionId == optionId) return option;
        }
        return null;
    }

        public static bool IsAlternative(string optionId, string key)
    {
        var option = Find(optionId);
        if (option == null) return false;
        foreach (var alternative in option.Alternatives)
        {
            if (alternative.Key == key) return true;
        }
        return false;
    }
}