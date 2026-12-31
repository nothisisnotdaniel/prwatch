using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PRWatch.Link;

/// <summary>The one JSON form of everything that crosses <see cref="IWorkerLink"/>. It loses nothing, unlike
/// <see cref="PrWatchJson"/> (the form of the API and the files): times keep every tick, and every map keeps its
/// keys in their order and compares them ordinally. Reading is strict: an unknown or repeated property, a missing
/// required one and a null where none belongs throw a <see cref="JsonException"/>.</summary>
internal static class LinkJson
{
    /// <summary>For <see cref="Write"/> and <see cref="Read"/>; the contract test reads the form of each type from
    /// it.</summary>
    internal static readonly JsonSerializerOptions Options = Create();

    public static byte[] Write<T>(T value)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        return JsonSerializer.SerializeToUtf8Bytes(value, Options);
    }

    public static T Read<T>(byte[] json)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(json);
        return JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("no value");
    }

    private static JsonSerializerOptions Create()
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Strict)
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            // A number that is not finite is no JSON number; it crosses as its name.
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };
        // One line per value type of a sorted map: without it the map would come back sorted by culture.
        options.Converters.Add(new OrdinalMapConverter<DateTimeOffset>());
        options.Converters.Add(new OrdinalMapConverter<RunStatus>());
        options.Converters.Add(new OrdinalMapConverter<TapStatus>());
        options.Converters.Add(new OrdinalMapConverter<StatusError>());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    /// <summary>A sorted map as a JSON object, read back with ordinal keys (the serializer's own reading sorts them
    /// by culture).</summary>
    private sealed class OrdinalMapConverter<T> : JsonConverter<ImmutableSortedDictionary<string, T>>
    {
        public override ImmutableSortedDictionary<string, T> Read(ref Utf8JsonReader reader, Type typeToConvert,
            JsonSerializerOptions options)
        {
            Dictionary<string, T> map = JsonSerializer.Deserialize<Dictionary<string, T>>(ref reader, options)
                ?? throw new JsonException("no map");
            return map.ToImmutableSortedDictionary(StringComparer.Ordinal);
        }

        public override void Write(Utf8JsonWriter writer, ImmutableSortedDictionary<string, T> value,
            JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            foreach ((string key, T item) in value)
            {
                writer.WritePropertyName(key);
                JsonSerializer.Serialize(writer, item, options);
            }

            writer.WriteEndObject();
        }
    }
}
