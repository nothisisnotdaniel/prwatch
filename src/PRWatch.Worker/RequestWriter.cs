using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Link;

namespace PRWatch;

/// <summary>Checks a <c>review</c>, <c>merge</c> or <c>cancel</c> body and writes
/// <c>factory/prs/&lt;repo&gt;-&lt;n&gt;/request.json</c> (<c>{"action","headSha","consent"}</c>, <c>0600</c>)
/// atomically through no-follow folder descriptors (<see cref="FolderHandleWriter"/>): never through a symlink,
/// only directly inside <c>&lt;root&gt;/factory/prs/</c> of the request's own root, missing folders created as
/// <c>0700</c>. A signed request has three more keys (<see cref="SignedFileBytes"/>). It also removes a signed request
/// file that has expired (<see cref="RemoveExpired"/>), and no other. Only the checked number and the project matched
/// against that root's discovered list shape the path.</summary>
internal static class RequestWriter
{
    public const int MaxBodyBytes = RequestCommand.MaxBodyBytes;

    public const int MaxFileBytes = 4096;

    public const string FileName = "request.json";

    public const string Review = "review";

    public const string Merge = "merge";

    public const string Cancel = "cancel";

    /// <summary>How long the Game Factory accepts a signed request.</summary>
    public static readonly TimeSpan SignedLifetime = TimeSpan.FromHours(24);

    private const string IssuedAtFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    private static readonly string[] SignedKeys = ["action", "headSha", "consent", "issuedAt", "nonce", "mac"];

    private static readonly string[] BaseKeys = ["root", "project", "number", "headSha"];

    private static readonly string[] ReviewKeys = ["root", "project", "number", "headSha", "consent"];

    /// <summary>The key of the signature, in a tap and in a settings change (<see cref="SettingsBody"/>).</summary>
    public const string FaceIdKey = "faceId";

    private static readonly string[] FaceIdKeys =
        ["challenge", "credentialId", "authenticatorData", "clientDataJson", "signature"];

    /// <summary>The request in <paramref name="body"/> when it keeps every rule for <paramref name="action"/>, else
    /// <c>null</c>: a JSON object of at most <see cref="MaxBodyBytes"/> with only the allowed keys (each once), a
    /// <c>root</c> that is a kind of <see cref="RootKinds"/> for which <paramref name="projectsOf"/> gives a list
    /// (a configured root), a project in that root's list only, an integer number from 1 to
    /// <see cref="PrRules.MaxNumber"/>, a 40-hex head and, for <c>review</c> only, a bool <c>consent</c>. Any body may
    /// have a <c>faceId</c> of the right form, given in <paramref name="faceId"/>; whether it is a good signature is
    /// <see cref="TapChecks"/>'s question.</summary>
    public static PrRequest? Parse(string action, byte[] body,
        Func<string, IReadOnlyCollection<string>?> projectsOf, out TapFaceId? faceId)
    {
        faceId = null;
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(projectsOf);
        if (!PrRules.Requests.Contains(action, StringComparer.Ordinal) || body.Length > MaxBodyBytes)
        {
            return null;
        }

        bool review = action == Review;
        string[] allowed = review ? ReviewKeys : BaseKeys;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement top = document.RootElement;
            if (top.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            HashSet<string> seen = new(StringComparer.Ordinal);
            foreach (JsonProperty property in top.EnumerateObject())
            {
                if ((property.Name != FaceIdKey && !allowed.Contains(property.Name, StringComparer.Ordinal))
                    || !seen.Add(property.Name))
                {
                    return null;
                }
            }

            if (!top.TryGetProperty("root", out JsonElement rootValue)
                || rootValue.ValueKind != JsonValueKind.String
                || rootValue.GetString() is not { } root
                || !RootKinds.IsKind(root)
                || projectsOf(root) is not { } projects
                || !top.TryGetProperty("project", out JsonElement projectValue)
                || projectValue.ValueKind != JsonValueKind.String
                || projectValue.GetString() is not { } project
                || !PrRules.IsProjectName(project)
                || !projects.Contains(project, StringComparer.Ordinal)
                || !top.TryGetProperty("number", out JsonElement numberValue)
                || numberValue.ValueKind != JsonValueKind.Number
                || !numberValue.TryGetInt32(out int number)
                || !PrRules.IsNumber(number)
                || !top.TryGetProperty("headSha", out JsonElement shaValue)
                || shaValue.ValueKind != JsonValueKind.String
                || shaValue.GetString() is not { } headSha
                || !PrRules.IsSha(headSha))
            {
                return null;
            }

            bool consent = false;
            if (review)
            {
                if (!top.TryGetProperty("consent", out JsonElement consentValue)
                    || consentValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return null;
                }

                consent = consentValue.GetBoolean();
            }

            if (top.TryGetProperty(FaceIdKey, out JsonElement signed))
            {
                faceId = ReadFaceId(signed);
                if (faceId is null)
                {
                    return null;
                }
            }

            return new PrRequest(root, action, project, number, headSha, consent);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a name or text that is no valid UTF-16 ("\ud800").
            return null;
        }
    }

    /// <summary>An object with exactly the five keys, each once and a base64url text; else <c>null</c>.</summary>
    public static TapFaceId? ReadFaceId(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, string> texts = new(StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject())
        {
            if (!FaceIdKeys.Contains(property.Name, StringComparer.Ordinal)
                || property.Value.ValueKind != JsonValueKind.String
                || property.Value.GetString() is not { } text
                || PasskeyRules.Bytes(text) is null
                || !texts.TryAdd(property.Name, text))
            {
                return null;
            }
        }

        if (texts.Count != FaceIdKeys.Length || !PasskeyRules.IsCredentialId(texts["credentialId"]))
        {
            return null;
        }

        return new TapFaceId
        {
            Challenge = texts["challenge"],
            CredentialId = texts["credentialId"],
            AuthenticatorData = texts["authenticatorData"],
            ClientDataJson = texts["clientDataJson"],
            Signature = texts["signature"],
        };
    }

    /// <summary>The file's bytes: exactly <c>{"action","headSha","consent"}</c>.</summary>
    public static byte[] FileBytes(PrRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Encoding.UTF8.GetBytes(Unsigned(request).ToJsonString());
    }

    /// <summary>The bytes of a signed file: the three keys of <see cref="FileBytes"/> and <c>issuedAt</c>,
    /// <c>nonce</c> and <c>mac</c>.</summary>
    public static byte[] SignedFileBytes(PrRequest request, string issuedAt, string nonce, string mac)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(issuedAt);
        ArgumentNullException.ThrowIfNull(nonce);
        ArgumentNullException.ThrowIfNull(mac);
        JsonObject file = Unsigned(request);
        file["issuedAt"] = issuedAt;
        file["nonce"] = nonce;
        file["mac"] = mac;
        return Encoding.UTF8.GetBytes(file.ToJsonString());
    }

    /// <summary><paramref name="time"/> as <c>issuedAt</c>: UTC, whole seconds.</summary>
    public static string IssuedAt(DateTimeOffset time)
    {
        return time.UtcDateTime.ToString(IssuedAtFormat, CultureInfo.InvariantCulture);
    }

    private static JsonObject Unsigned(PrRequest request)
    {
        return new JsonObject
        {
            ["action"] = request.Action,
            ["headSha"] = request.HeadSha,
            ["consent"] = request.Consent,
        };
    }

    /// <summary>The request file's path for <paramref name="request"/> under <paramref name="root"/>.</summary>
    public static string PathFor(string root, PrRequest request)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(request);
        return Path.Combine(root, "factory", "prs", PrRules.PrFolder(request.Project, request.Number), FileName);
    }

    /// <summary>Test-only: called with <c>"folders-open"</c> once every folder is open and with
    /// <c>"before-rename"</c> once the temp file is written. Null in production.</summary>
    internal static Action<string>? BeforeStep { get; set; }

    /// <summary>Test-only: <c>false</c> makes <see cref="Write"/> act as on an unsupported platform. Null in
    /// production, where the OS and architecture decide.</summary>
    internal static bool? PlatformSupportedOverride { get; set; }

    /// <summary>Writes the unsigned form of <paramref name="request"/>
    /// (<see cref="Write(string, PrRequest, byte[])"/>).</summary>
    public static bool Write(string root, PrRequest request)
    {
        return Write(root, request, FileBytes(request));
    }

    /// <summary>Writes <paramref name="bytes"/> as the request file through no-follow folder descriptors (<see
    /// cref="FolderHandleWriter"/>), so a symlink swapped in at any path component during the write can't redirect it;
    /// <c>false</c> (nothing written, no link's target changed) when <c>factory/</c>, <c>factory/prs/</c>, the PR
    /// folder or the file is a symlink, when the folder name is not a single component directly inside
    /// <c>&lt;root&gt;/factory/prs/</c>, on a platform other than macOS or Linux glibc x64/arm64, or when the write
    /// fails.</summary>
    public static bool Write(string root, PrRequest request, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > MaxFileBytes || !(PlatformSupportedOverride ?? FolderHandleWriter.IsSupported))
        {
            return false;
        }

        string name = PrRules.PrFolder(request.Project, request.Number);
        if (!IsSingleComponent(name))
        {
            return false;
        }

        try
        {
            return FolderHandleWriter.Write(root, ["factory"], ["prs", name], FileName, bytes, BeforeStep);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Any refusal or failure is the fixed write_failed; the exception's text is never shown or logged.
            return false;
        }
    }

    /// <summary>Removes the PR's request file when it is a regular file in the signed form whose own <c>issuedAt</c> is
    /// more than <see cref="SignedLifetime"/> before <paramref name="now"/>; true when it was removed. Anything else
    /// there stays, and a failure is only false. <paramref name="beforeRemove"/> is a test's step between the check and
    /// the removal.</summary>
    public static bool RemoveExpired(string root, string project, int number, DateTimeOffset now, Action? beforeRemove)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(project);
        string name = PrRules.PrFolder(project, number);
        if (!IsSingleComponent(name))
        {
            return false;
        }

        try
        {
            return FolderHandleWriter.RemoveIf(root, ["factory", "prs", name], FileName, MaxFileBytes, bytes =>
            {
                if (!IsExpired(bytes, now))
                {
                    return false;
                }

                beforeRemove?.Invoke();
                return true;
            });
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    private static bool IsExpired(byte[] bytes, DateTimeOffset now)
    {
        if (bytes.Length > MaxFileBytes)
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            JsonElement top = document.RootElement;
            return top.ValueKind == JsonValueKind.Object
                && top.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)
                    .SequenceEqual(SignedKeys.Order(StringComparer.Ordinal), StringComparer.Ordinal)
                && top.GetProperty("issuedAt") is { ValueKind: JsonValueKind.String } value
                && DateTimeOffset.TryParseExact(value.GetString(), IssuedAtFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out DateTimeOffset issuedAt)
                && now - issuedAt > SignedLifetime;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a string that is no valid text.
            return false;
        }
    }

    /// <summary>True for a name that is one path component: not empty, <c>.</c> or <c>..</c>, without <c>/</c>
    /// or NUL.</summary>
    private static bool IsSingleComponent(string name)
    {
        return name.Length > 0 && name != "." && name != ".." && !name.Contains('/', StringComparison.Ordinal)
            && !name.Contains('\0', StringComparison.Ordinal);
    }
}
