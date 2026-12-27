using System.Security.Cryptography;
using System.Text;
using PRWatch.Link;

namespace PRWatch;

/// <summary>Signs a Merge or a Consent tap for the Game Factory with its key,
/// <c>&lt;root&gt;-factory-keys/pr-consent.key</c> beside the root (<c>docs/signed-requests.md</c>). Only a tap calls it,
/// and only in the worker. The key is read for each tap and never kept, logged or handed on.</summary>
internal static class RequestSigner
{
    public const string KeyFileName = "pr-consent.key";

    private const string KeyFolderSuffix = "-factory-keys";

    private const string Scheme = "gamefactory-pr-request-v1";

    private const int KeyBytes = 32;

    private const int KeyDigits = KeyBytes * 2;

    /// <summary>The digits and a line end of <c>\r\n</c>.</summary>
    private const int MaxKeyFileBytes = KeyDigits + 2;

    private const int NonceDigits = 32;

    /// <summary>Test-only: called with the key folder before every read of a key. Null in production.</summary>
    internal static Action<string>? BeforeKeyRead { get; set; }

    /// <summary>True for a tap the Game Factory accepts only signed: a merge or a review with consent in a
    /// <c>game</c> root. The key of any other tap is never looked at.</summary>
    public static bool Covers(PrRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Root == RootKinds.Game && (request.Action == RequestWriter.Merge || request.Consent);
    }

    /// <summary>The folder beside <paramref name="root"/> that holds its key, or <c>null</c> for a root without a name
    /// of its own.</summary>
    public static string? KeyFolder(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        string trimmed = Path.GetFullPath(root).TrimEnd('/');
        return trimmed.Length == 0 ? null : trimmed + KeyFolderSuffix;
    }

    /// <summary>Reads the key of <paramref name="root"/>: with <see cref="PrivateKeyRead.Read"/>
    /// <paramref name="key"/> holds its bytes, which the caller clears after use. Only
    /// <see cref="PrivateKeyRead.Missing"/> means that there is no key.</summary>
    public static PrivateKeyRead ReadKey(string root, out byte[] key)
    {
        key = [];
        if (KeyFolder(root) is not { } folder)
        {
            return PrivateKeyRead.Invalid;
        }

        BeforeKeyRead?.Invoke(folder);
        PrivateKeyRead read = PrivateFolder.ReadKey(folder, KeyFileName, MaxKeyFileBytes, out byte[] text);
        if (read != PrivateKeyRead.Read)
        {
            return read;
        }

        try
        {
            return TryParseKey(text, out key) ? PrivateKeyRead.Read : PrivateKeyRead.Invalid;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(text);
        }
    }

    /// <summary>The bytes of the signed request file for a tap at <paramref name="tappedAt"/>, with a new
    /// nonce.</summary>
    public static byte[] SignedFile(byte[] key, PrRequest request, DateTimeOffset tappedAt)
    {
        ArgumentNullException.ThrowIfNull(request);
        string issuedAt = RequestWriter.IssuedAt(tappedAt);
        string nonce = RandomNumberGenerator.GetHexString(NonceDigits, lowercase: true);
        return RequestWriter.SignedFileBytes(request, issuedAt, nonce, Mac(key, request, issuedAt, nonce));
    }

    /// <summary>The <c>mac</c> of <paramref name="request"/>: HMAC-SHA256 over the contract's lines, in lowercase
    /// hex.</summary>
    public static string Mac(byte[] key, PrRequest request, string issuedAt, string nonce)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        string text = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{Scheme}\n{request.Project}\n{request.Number}\n{request.Action}\n{request.HeadSha}\n")
            + (request.Consent ? "true" : "false") + "\n" + issuedAt + "\n" + nonce;
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>True for exactly 64 lowercase hex digits and an optional line end.</summary>
    private static bool TryParseKey(byte[] text, out byte[] key)
    {
        key = [];
        if (text.Length < KeyDigits
            || text.AsSpan(KeyDigits) is not ([] or [(byte)'\n'] or [(byte)'\r', (byte)'\n'])
            || text.AsSpan(0, KeyDigits).ContainsAnyExcept("0123456789abcdef"u8))
        {
            return false;
        }

        key = Convert.FromHexString(text.AsSpan(0, KeyDigits));
        return true;
    }
}
