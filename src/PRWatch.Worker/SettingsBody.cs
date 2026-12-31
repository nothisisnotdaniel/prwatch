using System.Text;
using System.Text.Json;
using PRWatch.Link;

namespace PRWatch;

/// <summary>The body of a settings change: the change alone, or <c>{"change":"…","faceId":{…}}</c>, where
/// <c>change</c> is the JSON text that was signed.</summary>
/// <param name="Change">The bytes that are hashed, parsed and applied, so what is saved is what was signed.</param>
/// <param name="FaceId">The signature, not checked yet (<see cref="TapChecks"/>), or <c>null</c>.</param>
/// <param name="IsSwitchOff">True for an unsigned body that is exactly <c>{"enabled":false}</c>.</param>
internal sealed record SettingsBody(byte[] Change, TapFaceId? FaceId, bool IsSwitchOff)
{
    private const string ChangeKey = "change";

    /// <summary>The keys of a signed change, all of them needed.</summary>
    internal static readonly string[] SignedKeys = [ChangeKey, TapBody.FaceIdKey];

    /// <summary>Reads <paramref name="body"/>; <c>null</c> when it has a <c>faceId</c> but not the form of a signed
    /// change: exactly the two keys, each once. Throws a <see cref="JsonException"/> for a body that is no
    /// JSON.</summary>
    public static SettingsBody? Read(byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement top = document.RootElement;
        if (top.ValueKind != JsonValueKind.Object
            || !top.TryGetProperty(TapBody.FaceIdKey, out JsonElement signed))
        {
            return new SettingsBody(body, null, SettingsRules.IsSwitchOff(top));
        }

        try
        {
            return top.EnumerateObject().Count() == SignedKeys.Length
                && top.TryGetProperty(ChangeKey, out JsonElement change)
                && change.ValueKind == JsonValueKind.String
                && TapBody.ReadFaceId(signed) is { } faceId
                ? new SettingsBody(Encoding.UTF8.GetBytes(change.GetString()!), faceId, IsSwitchOff: false)
                : null;
        }
        catch (InvalidOperationException)
        {
            // A name or text that is no valid UTF-16 ("\ud800").
            return null;
        }
    }
}
