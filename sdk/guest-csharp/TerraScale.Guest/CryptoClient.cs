using System.Text.Json;

namespace TerraScale.Guest;

public sealed record XmlSigned(string CertificateNotAfter, byte[] SignedXml);
public sealed record VerifyOutcome(bool Valid);
public sealed record CertificateInfo(string Subject, string Issuer, string SerialNumber, string NotBefore, string NotAfter);

public readonly union XmlSignResult(XmlSigned, HostError);
public readonly union VerifyResult(VerifyOutcome, HostError);
public readonly union CertificateResult(CertificateInfo, HostError);

public sealed class CryptoClient
{
    public XmlSignResult SignXml(string certificate, string referenceId, string algorithm, ReadOnlySpan<byte> xml)
    {
        return GuestAbi.Call(HostModule.Crypto, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "signXml");
            w.WriteString("certificate", certificate);
            w.WriteString("referenceId", referenceId);
            w.WriteString("algorithm", algorithm);
            w.WriteEndObject();
        }, xml) switch
        {
            HostRawOk ok => new XmlSigned(
                GuestJson.GetString(ok.Result, "certificateNotAfter"),
                ok.Body.ToArray()),
            HostError err => err,
        };
    }

    public BytesResult Sign(string key, string algorithm, ReadOnlySpan<byte> data)
    {
        return GuestAbi.Call(HostModule.Crypto, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "sign");
            w.WriteString("key", key);
            w.WriteString("algorithm", algorithm);
            w.WriteEndObject();
        }, data) switch
        {
            HostRawOk ok => new BytePayload(ok.Body.ToArray()),
            HostError err => err,
        };
    }

    public VerifyResult Verify(string key, string algorithm, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> data) =>
        VerifyBase64(key, algorithm, Convert.ToBase64String(signature), data);

    public VerifyResult VerifyBase64(string key, string algorithm, string signatureBase64, ReadOnlySpan<byte> data)
    {
        return GuestAbi.Call(HostModule.Crypto, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "verify");
            w.WriteString("key", key);
            w.WriteString("algorithm", algorithm);
            w.WriteString("signature", signatureBase64);
            w.WriteEndObject();
        }, data) switch
        {
            HostRawOk ok => new VerifyOutcome(GuestJson.GetBool(ok.Result, "valid")),
            HostError err => err,
        };
    }

    public CertificateResult Certificate(string certificate)
    {
        return GuestAbi.Call(HostModule.Crypto, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "certificate");
            w.WriteString("certificate", certificate);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new CertificateInfo(
                GuestJson.GetString(ok.Result, "subject"),
                GuestJson.GetString(ok.Result, "issuer"),
                GuestJson.GetString(ok.Result, "serialNumber"),
                GuestJson.GetString(ok.Result, "notBefore"),
                GuestJson.GetString(ok.Result, "notAfter")),
            HostError err => err,
        };
    }

    public BytesResult Hash(string algorithm, ReadOnlySpan<byte> data)
    {
        return GuestAbi.Call(HostModule.Crypto, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "hash");
            w.WriteString("algorithm", algorithm);
            w.WriteEndObject();
        }, data) switch
        {
            HostRawOk ok => new BytePayload(ok.Body.ToArray()),
            HostError err => err,
        };
    }

    public BytesResult Hmac(string secret, string algorithm, ReadOnlySpan<byte> data)
    {
        return GuestAbi.Call(HostModule.Crypto, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "hmac");
            w.WriteString("secret", secret);
            w.WriteString("algorithm", algorithm);
            w.WriteEndObject();
        }, data) switch
        {
            HostRawOk ok => new BytePayload(ok.Body.ToArray()),
            HostError err => err,
        };
    }

    public bool VerifyHmacHex(string secret, string algorithm, ReadOnlySpan<byte> data, string signature)
    {
        return Hmac(secret, algorithm, data) is BytePayload mac &&
            FixedTimeEquals(Convert.ToHexStringLower(mac.Bytes), signature);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining |
        System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)]
    private static bool FixedTimeEquals(string expected, string supplied)
    {
        if (expected.Length != supplied.Length) return false;
        var difference = 0;
        for (var i = 0; i < expected.Length; i++) difference |= expected[i] ^ supplied[i];
        return difference == 0;
    }

    public BytesResult Random(int bytes)
    {
        return GuestAbi.Call(HostModule.Crypto, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "random");
            w.WriteNumber("bytes", bytes);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new BytePayload(ok.Body.ToArray()),
            HostError err => err,
        };
    }
}
