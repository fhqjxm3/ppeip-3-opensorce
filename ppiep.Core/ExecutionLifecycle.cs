using System;
using System.Collections.Generic;

namespace ppiep.Core;

public enum EffectState
{
    NotApplied,
    Applying,
    AppliedUnverified,
    Verified,
    Failed,
    CancelledNotApplied,
    UnknownEffect,
    Compensated,
}

public enum StepRequirement { Required, Optional, NotRequested }

public enum CommandAggregate
{
    Succeeded,
    Partial,
    FailedNoEffect,
    CancelledNoEffect,
    UnknownEffect,
    WriteNotRequested,
    Compensated,
}

public sealed record InvocationIntent(
    string CommandId,
    string InvocationId,
    IReadOnlyList<string> SelectedPolicyKeys,
    IReadOnlyList<string> TargetResources,
    string? OutputLocation,
    string? OverwriteScope);

public sealed record ResourceSnapshot(
    string ResourceId,
    string Revision,
    string Scope,
    string? SourceSha256,
    string SchemaVersion,
    DateTimeOffset ReadUtc);

public sealed record ResourceReceipt(
    string EffectKey,
    string ResourceId,
    string AttemptId,
    EffectState State,
    bool ReadbackVerified,
    string? Diagnostic);

public static class ResultAggregator
{
        public static CommandAggregate Aggregate(
        IReadOnlyList<(StepRequirement Requirement, ResourceReceipt Receipt)> steps,
        bool writeRequested)
    {
        if (steps == null) throw new ArgumentNullException(nameof(steps));
        if (!writeRequested) return CommandAggregate.WriteNotRequested;

        var required = new List<ResourceReceipt>();
        foreach (var (requirement, receipt) in steps)
        {
            if (receipt == null) throw new ArgumentException("receipt 누락 — 성공 주장 금지");
            if (requirement == StepRequirement.Required) required.Add(receipt);
        }
        if (required.Count == 0) return CommandAggregate.UnknownEffect;

        bool anyUnknown = false, anyApplied = false,
             anyFailed = false, anyCancelled = false, anyCompensated = false,
             allVerified = true, allCompensated = true;
        foreach (var receipt in required)
        {
            switch (receipt.State)
            {
                case EffectState.UnknownEffect:
                case EffectState.Applying:
                    anyUnknown = true;
                    allVerified = false;
                    allCompensated = false;
                    break;
                case EffectState.Verified:
                    anyApplied = true;
                    allCompensated = false;
                    break;
                case EffectState.AppliedUnverified:
                    anyApplied = true;
                    allVerified = false;
                    allCompensated = false;
                    break;
                case EffectState.Failed:
                    anyFailed = true;
                    allVerified = false;
                    allCompensated = false;
                    break;
                case EffectState.CancelledNotApplied:
                    anyCancelled = true;
                    allVerified = false;
                    allCompensated = false;
                    break;
                case EffectState.NotApplied:
                    allVerified = false;
                    allCompensated = false;
                    break;
                case EffectState.Compensated:
                    anyCompensated = true;
                    allVerified = false;
                    break;
            }
        }

        if (anyUnknown) return CommandAggregate.UnknownEffect;
        if (allCompensated && anyCompensated) return CommandAggregate.Compensated;
        if (allVerified) return CommandAggregate.Succeeded;
        if (anyApplied) return CommandAggregate.Partial;
        if (anyFailed) return CommandAggregate.FailedNoEffect;
        if (anyCancelled) return CommandAggregate.CancelledNoEffect;
        return CommandAggregate.UnknownEffect;
    }

        public static int VerifiedCount(
        IReadOnlyList<(StepRequirement Requirement, ResourceReceipt Receipt)> steps)
    {
        if (steps == null) throw new ArgumentNullException(nameof(steps));
        int count = 0;
        foreach (var (requirement, receipt) in steps)
        {
            if (requirement != StepRequirement.NotRequested &&
                receipt != null && receipt.State == EffectState.Verified)
                count++;
        }
        return count;
    }
}