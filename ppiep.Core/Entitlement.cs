using System;
using System.Collections.Generic;

namespace ppiep.Core;

public enum EntitlementKind { Licensed, Trial, None }

public sealed record EntitlementResult(EntitlementKind Kind, LicenseInfo? License, TrialResult? Trial);

public sealed class EntitlementGate
{
    private readonly LicenseGate _gate;

    public EntitlementGate(LicenseVerifier? verifier = null)
        => _gate = new LicenseGate(verifier);

    public EntitlementResult Evaluate(string licenseStorePath, IEnumerable<string> trialPaths,
        string machineId, DateTimeOffset nowUtc)
    {
        var status = _gate.Check(licenseStorePath, nowUtc, machineId, out var info);
        if (status == LicenseStatus.Valid)
            return new EntitlementResult(EntitlementKind.Licensed, info, null);

        var trial = new TrialManager(trialPaths, machineId).Evaluate(nowUtc);
        return trial.State == TrialState.Active
            ? new EntitlementResult(EntitlementKind.Trial, null, trial)
            : new EntitlementResult(EntitlementKind.None, null, trial);
    }
}
