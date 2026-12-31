using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PRWatch.Link;

/// <summary>The address of a page server on another machine: <c>https://&lt;host&gt;[:&lt;port&gt;]</c> and nothing
/// else.</summary>
internal sealed record PageAddress
{
    private const int HttpsPort = 443;

    private const int MaxHost = 253;

    // \z, not $: $ would accept a trailing line break.
    private static readonly Regex Form = new(
        @"\Ahttps://(?<host>[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?)(?::(?<port>[1-9][0-9]{0,4}))?\z",
        RegexOptions.CultureInvariant);

    private PageAddress(string host, int port)
    {
        Host = host;
        Port = port;
    }

    /// <summary>The host in lower case.</summary>
    public string Host { get; }

    public int Port { get; }

    /// <summary>The host and port that the worker signs, the port always included.</summary>
    public string Signed => SignedForm(Host, Port);

    /// <summary>The address as it is stored and shown.</summary>
    public string Text => "https://" + Host + (Port == HttpsPort ? "" : ":" + Number(Port));

    /// <summary>Where the worker connects to: always TLS.</summary>
    public Uri Socket => new("wss://" + Host + ":" + Number(Port) + RemoteProtocol.Route);

    /// <summary>The address in <paramref name="text"/>, or <c>null</c>.</summary>
    public static PageAddress? Read(string? text)
    {
        if (text is null || Form.Match(text) is not { Success: true } match)
        {
            return null;
        }

        string host = match.Groups["host"].Value.ToLowerInvariant();
        int port = match.Groups["port"] is { Success: true } given
            ? int.Parse(given.Value, NumberStyles.None, CultureInfo.InvariantCulture)
            : HttpsPort;
        return host.Length <= MaxHost && port <= 65535 && Uri.CheckHostName(host) != UriHostNameType.Unknown
            ? new PageAddress(host, port)
            : null;
    }

    /// <summary><paramref name="host"/> in lower case with its port; without one the port of HTTPS.</summary>
    public static string SignedForm(string host, int? port)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.ToLowerInvariant() + ":" + Number(port ?? HttpsPort);
    }

    private static string Number(int port)
    {
        return port.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>The fixed forms of a worker's name and a pairing code. Both ends check them before they keep or show
/// one.</summary>
internal static class RemoteForms
{
    public const int MaxName = 40;

    public const int CodeDigits = 8;

    /// <summary>The name of a machine whose own name has no allowed character.</summary>
    public const string FallbackName = "worker";

    /// <summary>1 to 40 of <c>A-Z a-z 0-9 . _ -</c> and space.</summary>
    public static bool IsName(string? name)
    {
        return name is { Length: > 0 and <= MaxName } && name.All(IsNameCharacter);
    }

    /// <summary>Exactly 8 digits.</summary>
    public static bool IsCode(string? code)
    {
        return code is { Length: CodeDigits } && code.All(char.IsAsciiDigit);
    }

    /// <summary>The allowed characters of <paramref name="machineName"/>, cut to 40, or
    /// <see cref="FallbackName"/>.</summary>
    public static string DefaultName(string machineName)
    {
        ArgumentNullException.ThrowIfNull(machineName);
        string name = string.Concat(machineName.Where(IsNameCharacter).Take(MaxName));
        return name.Length > 0 ? name : FallbackName;
    }

    private static bool IsNameCharacter(char character)
    {
        return char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or ' ';
    }
}

/// <summary>A worker's key pair (ECDSA P-256) and the text that it signs.</summary>
internal static class RemoteKeys
{
    private const string Context = "PRWatch worker link 1";

    /// <summary>The object identifier of P-256.</summary>
    private const string CurveId = "1.2.840.10045.3.1.7";

    private const int MaxKeyText = 200;

    public static ECDsa Create()
    {
        return ECDsa.Create(ECCurve.NamedCurves.nistP256);
    }

    /// <summary>The public key in base64, the form that crosses the connection and is stored.</summary>
    public static string PublicText(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    /// <summary>What a worker signs, with its link number (<see cref="LinkProtocol.Number"/>). No part can hold a line
    /// break, so no two proofs share a text.</summary>
    public static byte[] Text(string purpose, string signedAddress, string challenge, string key, string name,
        int number)
    {
        return Encoding.UTF8.GetBytes(
            string.Join('\n', Context, purpose, signedAddress, challenge, key, name, LinkNumber.Text(number)));
    }

    public static string Sign(ECDsa key, byte[] text)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Convert.ToBase64String(key.SignData(text, HashAlgorithmName.SHA256));
    }

    /// <summary>True when <paramref name="signature"/> is the one of <paramref name="text"/> by the owner of
    /// <paramref name="publicText"/>.</summary>
    public static bool IsSigned(string publicText, string signature, byte[] text)
    {
        ArgumentNullException.ThrowIfNull(signature);
        using ECDsa? key = ReadPublic(publicText);
        byte[] bytes = new byte[MaxKeyText];
        return key is not null
            && Convert.TryFromBase64String(signature, bytes, out int length)
            && key.VerifyData(text, bytes.AsSpan(0, length), HashAlgorithmName.SHA256);
    }

    /// <summary>The same for a passkey's signature, which WebAuthn gives in the DER form.</summary>
    public static bool IsSignedByDevice(string publicText, byte[] signature, byte[] text)
    {
        using ECDsa? key = ReadPublic(publicText);
        try
        {
            return key is not null && key.VerifyData(
                text, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            // Not a signature.
            return false;
        }
    }

    /// <summary>True for a P-256 public key in exactly the form of <see cref="PublicText"/>.</summary>
    public static bool IsPublic(string? publicText)
    {
        using ECDsa? key = ReadPublic(publicText);
        return key is not null;
    }

    /// <summary>True for the curve that every worker's key is on.</summary>
    public static bool IsRightCurve(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.ExportParameters(includePrivateParameters: false).Curve.Oid?.Value == CurveId;
    }

    private static ECDsa? ReadPublic(string? publicText)
    {
        byte[] bytes = new byte[MaxKeyText];
        if (publicText is not { Length: > 0 and <= MaxKeyText }
            || !Convert.TryFromBase64String(publicText, bytes, out int length))
        {
            return null;
        }

        ECDsa key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(bytes.AsSpan(0, length), out _);
            if (IsRightCurve(key) && PublicText(key) == publicText)
            {
                return key;
            }
        }
        catch (CryptographicException)
        {
            // Not a key.
        }

        key.Dispose();
        return null;
    }
}
