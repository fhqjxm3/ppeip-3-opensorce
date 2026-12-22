using System;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public static class MachineId
{
    public static string Current()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            string? guid = key?.GetValue("MachineGuid") as string;
            if (guid != null && !string.IsNullOrWhiteSpace(guid)) return MachineFingerprint.FromRaw(guid);
        }
        catch
        {
        }
        return MachineFingerprint.FromRaw(Environment.MachineName);
    }
}
