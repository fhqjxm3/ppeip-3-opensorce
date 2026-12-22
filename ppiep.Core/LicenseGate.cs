using System;
using System.Collections.Generic;
using System.IO;

namespace ppiep.Core;

public sealed class LicenseGate
{
    private readonly LicenseVerifier _verifier;
    public LicenseGate(LicenseVerifier? verifier = null)
        => _verifier = verifier ?? new LicenseVerifier();

        public LicenseStatus Activate(string key, string storePath, DateTimeOffset nowUtc, out LicenseInfo? info)
        => Activate(key, storePath, nowUtc, null, out info);

        public LicenseStatus Activate(string key, string storePath, DateTimeOffset nowUtc, string? machineId, out LicenseInfo? info)
    {
        var status = _verifier.Verify(key, nowUtc, machineId, out info);
        if (status == LicenseStatus.Valid)
        {
            string? dir = Path.GetDirectoryName(storePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(storePath, key.Trim());
        }
        return status;
    }

        public LicenseStatus Check(string storePath, DateTimeOffset nowUtc, out LicenseInfo? info)
        => Check(storePath, nowUtc, null, out info);

        public LicenseStatus Check(string storePath, DateTimeOffset nowUtc, string? machineId, out LicenseInfo? info)
    {
        info = null;
        if (!File.Exists(storePath)) return LicenseStatus.Malformed;
        string key;
        try
        {
            key = File.ReadAllText(storePath).Trim();
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return LicenseStatus.Malformed;
        }
        return _verifier.Verify(key, nowUtc, machineId, out info);
    }

        public bool IsLicensed(string storePath, DateTimeOffset nowUtc)
        => Check(storePath, nowUtc, out _) == LicenseStatus.Valid;
}

public static class LicensePaths
{
    public static string DefaultStorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ppiep", "license.key");

    public static IReadOnlyList<string> DefaultTrialPaths => new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ppiep", "trial.json"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ppiep", "trial.json"),
    };
}
