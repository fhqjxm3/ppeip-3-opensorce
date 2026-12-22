using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.OpenSsl;

namespace ppiep.Core;

public enum LicenseStatus
{
    Valid,
    Malformed,
    BadSignature,
    WrongProduct,
    WrongMachine,
    Expired,
}

public sealed class LicenseInfo
{
    public LicenseInfo(string product, string edition, string licensee, string keyId,
        DateTimeOffset issuedUtc, DateTimeOffset? expiresUtc, string? machine = null)
    {
        Product = product;
        Edition = edition;
        Licensee = licensee;
        KeyId = keyId;
        IssuedUtc = issuedUtc;
        ExpiresUtc = expiresUtc;
        Machine = machine;
    }

    public string Product { get; }
    public string Edition { get; }
    public string Licensee { get; }
    public string KeyId { get; }
    public DateTimeOffset IssuedUtc { get; }
    public DateTimeOffset? ExpiresUtc { get; }
    public string? Machine { get; }
}

public static class LicenseKey
{
    public const string Prefix = "PPT1";
    public const string ProductName = "ppiep";
    public const string LegacyProductName = "ppiep tool";

        public const string DefaultPublicKey =
        "-----BEGIN PUBLIC KEY-----\n" +
        "MCowBQYDK2VwAyEA5VZSRhj8wbJiE3LTwmZBIycpG/09Ev+qQVk28ou/j2U=\n" +
        "-----END PUBLIC KEY-----\n";

        public static string EncodePayload(LicenseInfo info)
    {
        var obj = new JsonObject
        {
            ["product"] = info.Product,
            ["edition"] = info.Edition,
            ["licensee"] = info.Licensee,
            ["key_id"] = info.KeyId,
        };
        if (!string.IsNullOrEmpty(info.Machine)) obj["machine"] = info.Machine;
        obj["issued"] = info.IssuedUtc.ToUnixTimeSeconds();
        obj["expires"] = info.ExpiresUtc.HasValue ? info.ExpiresUtc.Value.ToUnixTimeSeconds() : null;
        byte[] json = Encoding.UTF8.GetBytes(obj.ToJsonString());
        return Base64UrlEncode(json);
    }

        public static string Format(string payloadB64, byte[] signature)
        => Prefix + "." + payloadB64 + "." + Base64UrlEncode(signature);

    public static string Base64UrlEncode(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Base64UrlDecode(string text)
    {
        string s = text.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
            case 1: throw new FormatException("invalid base64url length");
        }
        return Convert.FromBase64String(s);
    }
}

public sealed class LicenseVerifier
{
    private readonly Ed25519PublicKeyParameters _pub;

        public LicenseVerifier() : this(LicenseKey.DefaultPublicKey) { }

    public LicenseVerifier(string publicKeyPem)
    {
        using var reader = new StringReader(publicKeyPem);
        var pem = new PemReader(reader);
        object obj = pem.ReadObject();
        _pub = obj as Ed25519PublicKeyParameters
            ?? throw new ArgumentException("expected an Ed25519 public key (SPKI PEM)");
    }

        public LicenseStatus Verify(string licenseKey, DateTimeOffset nowUtc, out LicenseInfo? info)
        => Verify(licenseKey, nowUtc, null, out info);

        public LicenseStatus Verify(string licenseKey, DateTimeOffset nowUtc, string? machineId, out LicenseInfo? info)
    {
        info = null;
        if (string.IsNullOrEmpty(licenseKey)) return LicenseStatus.Malformed;
        string[] parts = licenseKey.Split('.');
        if (parts.Length != 3 || parts[0] != LicenseKey.Prefix) return LicenseStatus.Malformed;

        byte[] sig;
        JsonDocument doc;
        try
        {
            byte[] payloadBytes = LicenseKey.Base64UrlDecode(parts[1]);
            sig = LicenseKey.Base64UrlDecode(parts[2]);
            doc = JsonDocument.Parse(payloadBytes);
        }
        catch (Exception)
        {
            return LicenseStatus.Malformed;
        }

        using (doc)
        {
            byte[] msg = Encoding.ASCII.GetBytes(LicenseKey.Prefix + "." + parts[1]);
            var signer = new Ed25519Signer();
            signer.Init(false, _pub);
            signer.BlockUpdate(msg, 0, msg.Length);
            bool ok;
            try
            {
                ok = signer.VerifySignature(sig);
            }
            catch (Exception)
            {
                return LicenseStatus.Malformed;
            }
            if (!ok) return LicenseStatus.BadSignature;

            string product, edition, licensee, keyId;
            string? machine;
            long issued;
            long? expires;
            try
            {
                var root = doc.RootElement;
                product = root.GetProperty("product").GetString()!;
                edition = root.GetProperty("edition").GetString()!;
                licensee = root.GetProperty("licensee").GetString()!;
                keyId = root.GetProperty("key_id").GetString()!;
                machine = root.TryGetProperty("machine", out var mc) && mc.ValueKind == JsonValueKind.String
                    ? mc.GetString()
                    : null;
                issued = root.GetProperty("issued").GetInt64();
                expires = root.TryGetProperty("expires", out var ex) && ex.ValueKind != JsonValueKind.Null
                    ? ex.GetInt64()
                    : (long?)null;
            }
            catch (Exception)
            {
                return LicenseStatus.Malformed;
            }

            if (product != LicenseKey.ProductName && product != LicenseKey.LegacyProductName) return LicenseStatus.WrongProduct;
            if (!string.IsNullOrEmpty(machine) &&
                !string.Equals(machine, machineId, StringComparison.OrdinalIgnoreCase))
                return LicenseStatus.WrongMachine;
            var issuedUtc = DateTimeOffset.FromUnixTimeSeconds(issued);
            DateTimeOffset? expiresUtc = expires.HasValue
                ? DateTimeOffset.FromUnixTimeSeconds(expires.Value)
                : (DateTimeOffset?)null;
            if (expiresUtc.HasValue && nowUtc > expiresUtc.Value) return LicenseStatus.Expired;

            info = new LicenseInfo(product, edition, licensee, keyId, issuedUtc, expiresUtc, machine);
            return LicenseStatus.Valid;
        }
    }
}
