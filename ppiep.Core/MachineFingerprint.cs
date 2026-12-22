using System;
using System.Security.Cryptography;
using System.Text;

namespace ppiep.Core;

public static class MachineFingerprint
{
    public static string FromRaw(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("machine identifier must not be empty", nameof(raw));
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
        var sb = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}
