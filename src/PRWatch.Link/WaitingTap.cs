using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PRWatch.Link;

/// <summary>What makes a tap a waiting one, <c>waiting</c> in its body (<c>docs/waiting-taps.md</c>): the page makes
/// both when the user taps while the worker is away. Pure: it reads no file and no clock.</summary>
internal sealed record WaitingMark
{
    /// <summary>How long a tap may wait, from <see cref="TappedAt"/>.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>How far <see cref="TappedAt"/> may be from the clock of who judges a new tap.</summary>
    public static readonly TimeSpan MaxClockGap = TimeSpan.FromMinutes(5);

    private const int IdBytes = 32;

    private const string TappedAtFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>32 random bytes in base64url. A tap counts at most once by it.</summary>
    public required string Id { get; init; }

    /// <summary>When the user tapped, by the clock of the device: UTC, whole milliseconds.</summary>
    public required DateTimeOffset TappedAt { get; init; }

    public static bool IsId(string? text)
    {
        return PasskeyRules.Bytes(text) is { Length: IdBytes };
    }

    /// <summary><paramref name="time"/> in the one form of <c>tappedAt</c>, which the signature covers.</summary>
    public static string TimeText(DateTimeOffset time)
    {
        return time.UtcDateTime.ToString(TappedAtFormat, CultureInfo.InvariantCulture);
    }

    /// <summary>The time in the form of <see cref="TimeText"/>, or <c>null</c> for any other text.</summary>
    public static DateTimeOffset? Time(string? text)
    {
        return DateTimeOffset.TryParseExact(text, TappedAtFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out DateTimeOffset time) ? time : null;
    }

    /// <summary>True from 24 hours after the tap on.</summary>
    public bool IsExpired(DateTimeOffset now)
    {
        return now - TappedAt >= Lifetime;
    }

    /// <summary>True when the tap is more than <see cref="MaxClockGap"/> ahead of <paramref name="now"/>.</summary>
    public bool IsAhead(DateTimeOffset now)
    {
        return TappedAt - now > MaxClockGap;
    }
}

/// <summary>The body of a tap in its one strict form, for the worker and the page server. Whether the project exists
/// and the signature is good are the worker's questions.</summary>
internal sealed record TapBody
{
    /// <summary>The key of the signature, in a tap and in a settings change.</summary>
    public const string FaceIdKey = "faceId";

    /// <summary>The key of a waiting tap's <see cref="WaitingMark"/>.</summary>
    public const string WaitingKey = "waiting";

    private const string ConsentKey = "consent";

    private const string IdKey = "id";

    private const string TappedAtKey = "tappedAt";

    /// <summary>The keys of the signature, all of them needed.</summary>
    internal static readonly string[] FaceIdKeys =
        ["challenge", "credentialId", "authenticatorData", "clientDataJson", "signature"];

    /// <summary>The keys of a <see cref="WaitingMark"/>, all of them needed.</summary>
    internal static readonly string[] WaitingKeys = [IdKey, TappedAtKey];

    private static readonly string[] BaseKeys = ["root", "project", "number", "headSha"];

    private static readonly string[] MergeKeys = [.. BaseKeys, FaceIdKey, WaitingKey];

    private static readonly string[] ReviewKeys = [.. MergeKeys, ConsentKey];

    private static readonly string[] CancelKeys = [.. BaseKeys, FaceIdKey];

    public required PrRequest Request { get; init; }

    /// <summary>The signature, not checked yet, or <c>null</c>.</summary>
    public TapFaceId? FaceId { get; init; }

    /// <summary>Not <c>null</c> for a waiting tap.</summary>
    public WaitingMark? Waiting { get; init; }

    /// <summary>The keys that the body of <paramref name="action"/>, one of <see cref="PrRules.Requests"/>, may
    /// have.</summary>
    internal static string[] KeysOf(string action)
    {
        return action switch
        {
            PrActions.Review => ReviewKeys,
            PrActions.Cancel => CancelKeys,
            _ => MergeKeys,
        };
    }

    /// <summary>The tap in <paramref name="body"/> when it keeps every rule for <paramref name="action"/>, else
    /// <c>null</c>: a JSON object of at most <see cref="RequestCommand.MaxBodyBytes"/> with only the allowed keys (each
    /// once), a <c>root</c> of <see cref="RootKinds"/>, a project's name, an integer number from 1 to
    /// <see cref="PrRules.MaxNumber"/>, a 40-hex head and, for <c>review</c> only, a bool <c>consent</c>. Any body may
    /// have a <c>faceId</c> of the right form, and a review or merge a <c>waiting</c> of the right form.</summary>
    public static TapBody? Read(string action, byte[] body)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(body);
        if (!PrRules.Requests.Contains(action, StringComparer.Ordinal) || body.Length > RequestCommand.MaxBodyBytes)
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            return Read(action, document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a name or text that is no valid UTF-16 ("\ud800").
            return null;
        }
    }

    /// <summary>True for a JSON object with the key <see cref="WaitingKey"/>, whatever else is wrong with it.</summary>
    public static bool NamesWaiting(byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(WaitingKey, out _);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>An object with exactly the five keys, each once and a base64url text; else <c>null</c>.</summary>
    public static TapFaceId? ReadFaceId(JsonElement value)
    {
        if (ReadTexts(value, FaceIdKeys) is not { } texts
            || texts.Values.Any(text => PasskeyRules.Bytes(text) is null)
            || !PasskeyRules.IsCredentialId(texts["credentialId"]))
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

    /// <summary>The bytes that <see cref="Read(string, byte[])"/> reads back as the same tap.</summary>
    public byte[] Write()
    {
        JsonObject body = new()
        {
            ["root"] = Request.Root,
            ["project"] = Request.Project,
            ["number"] = Request.Number,
            ["headSha"] = Request.HeadSha,
        };
        if (Request.Action == PrActions.Review)
        {
            body[ConsentKey] = Request.Consent;
        }

        if (FaceId is { } faceId)
        {
            body[FaceIdKey] = new JsonObject
            {
                ["challenge"] = faceId.Challenge,
                ["credentialId"] = faceId.CredentialId,
                ["authenticatorData"] = faceId.AuthenticatorData,
                ["clientDataJson"] = faceId.ClientDataJson,
                ["signature"] = faceId.Signature,
            };
        }

        if (Waiting is { } waiting)
        {
            body[WaitingKey] = new JsonObject
            {
                [IdKey] = waiting.Id,
                [TappedAtKey] = WaitingMark.TimeText(waiting.TappedAt),
            };
        }

        return Encoding.UTF8.GetBytes(body.ToJsonString());
    }

    private static TapBody? Read(string action, JsonElement top)
    {
        if (top.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string[] allowed = KeysOf(action);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JsonProperty property in top.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
            {
                return null;
            }
        }

        if (!top.TryGetProperty("root", out JsonElement rootValue)
            || rootValue.ValueKind != JsonValueKind.String
            || rootValue.GetString() is not { } root
            || !RootKinds.IsKind(root)
            || !top.TryGetProperty("project", out JsonElement projectValue)
            || projectValue.ValueKind != JsonValueKind.String
            || projectValue.GetString() is not { } project
            || !PrRules.IsProjectName(project)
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
        if (action == PrActions.Review)
        {
            if (!top.TryGetProperty(ConsentKey, out JsonElement consentValue)
                || consentValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            consent = consentValue.GetBoolean();
        }

        TapFaceId? faceId = null;
        WaitingMark? waiting = null;
        if ((top.TryGetProperty(FaceIdKey, out JsonElement signed) && (faceId = ReadFaceId(signed)) is null)
            || (top.TryGetProperty(WaitingKey, out JsonElement mark) && (waiting = ReadWaiting(mark)) is null))
        {
            return null;
        }

        return new TapBody
        {
            Request = new PrRequest(root, action, project, number, headSha, consent),
            FaceId = faceId,
            Waiting = waiting,
        };
    }

    private static WaitingMark? ReadWaiting(JsonElement value)
    {
        return ReadTexts(value, WaitingKeys) is { } texts
            && WaitingMark.IsId(texts[IdKey])
            && WaitingMark.Time(texts[TappedAtKey]) is { } tappedAt
            ? new WaitingMark { Id = texts[IdKey], TappedAt = tappedAt }
            : null;
    }

    /// <summary>The texts of an object with exactly <paramref name="keys"/>, each once; else <c>null</c>.</summary>
    private static Dictionary<string, string>? ReadTexts(JsonElement value, string[] keys)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, string> texts = new(StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject())
        {
            if (!keys.Contains(property.Name, StringComparer.Ordinal)
                || property.Value.ValueKind != JsonValueKind.String
                || property.Value.GetString() is not { } text
                || !texts.TryAdd(property.Name, text))
            {
                return null;
            }
        }

        return texts.Count == keys.Length ? texts : null;
    }
}

/// <summary>What the page needs to have a waiting tap signed while the worker is away: public values only, no
/// challenge.</summary>
internal sealed record WaitingSetup
{
    /// <summary>The page's address as the machine's own setup has it.</summary>
    public required string Address { get; init; }

    /// <summary>The machine's <c>machine-id</c>, a line of the signed text.</summary>
    public required Guid Machine { get; init; }

    /// <summary>The credential IDs of the devices registered for <see cref="Address"/>, in base64url.</summary>
    public required IReadOnlyList<string> Credentials { get; init; }
}
