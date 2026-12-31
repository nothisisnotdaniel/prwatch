using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Everything that the page server and the worker must agree on, as one text for
/// <see cref="LinkContractTests"/>. The forms of the messages come from the serializer's own description of the types,
/// the keys and codes from the lists that the code itself uses.</summary>
internal static class LinkContract
{
    private const string Challenge = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";

    /// <summary>The types that a message starts with.</summary>
    public static readonly Type[] Messages =
    [
        typeof(LinkCall), typeof(LinkAnswer), typeof(RemoteChallenge), typeof(RemoteProof), typeof(RemoteNews),
        typeof(RemoteReply),
        // Crosses as the body of a DeviceCommand.
        typeof(DeviceRegistration),
    ];

    public static string Text()
    {
        StringBuilder text = new();
        Section(text, "values", Values());
        Section(text, "codes", Codes());
        Section(text, "bodies", Bodies());
        Section(text, "signed", Signed());
        Section(text, "samples", Samples());
        text.Append("# types\n").Append(Types(Messages));
        return text.ToString();
    }

    /// <summary>The JSON form of <paramref name="messages"/> and of every type that they reach, sorted by
    /// name.</summary>
    public static string Types(params Type[] messages)
    {
        SortedDictionary<string, string> forms = new(StringComparer.Ordinal);
        Queue<Type> left = new(messages);
        while (left.TryDequeue(out Type? type))
        {
            if (forms.ContainsKey(Name(type)))
            {
                continue;
            }

            forms[Name(type)] = Form(type, left);
        }

        return string.Concat(forms.Select(form => form.Key + "\n" + form.Value));
    }

    private static string Form(Type type, Queue<Type> left)
    {
        if (type.IsEnum)
        {
            return "  values: " + string.Join(", ", Enum.GetNames(type).Select(name =>
                name + "=" + Convert.ToInt64(Enum.Parse(type, name), CultureInfo.InvariantCulture))) + "\n";
        }

        JsonTypeInfo info = LinkJson.Options.GetTypeInfo(type);
        if (info.Kind != JsonTypeInfoKind.Object)
        {
            foreach (Type part in Parts(type))
            {
                left.Enqueue(part);
            }

            return "  " + info.Kind + "\n";
        }

        List<string> lines = [];
        foreach (JsonPropertyInfo property in info.Properties)
        {
            left.Enqueue(property.PropertyType);
            bool required = property.IsRequired || property.AssociatedParameter is { HasDefaultValue: false };
            bool nullable = property.IsGetNullable || property.IsSetNullable
                || Nullable.GetUnderlyingType(property.PropertyType) is not null;
            lines.Add("  " + property.Name + ": " + Name(property.PropertyType) + (nullable ? "?" : "")
                + (required ? " required" : "") + (property.Set is null && property.AssociatedParameter is null
                    ? " written only" : "") + "\n");
        }

        return string.Concat(lines.Order(StringComparer.Ordinal));
    }

    private static Type[] Parts(Type type)
    {
        return type.IsArray ? [type.GetElementType()!] : type.GetGenericArguments();
    }

    /// <summary>The type's name with its parts, without a namespace or the type that it is nested in.</summary>
    private static string Name(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } value)
        {
            return Name(value);
        }

        if (type.IsArray)
        {
            return Name(type.GetElementType()!) + "[]";
        }

        return type.IsGenericType
            ? type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)] + "<"
                + string.Join(", ", type.GetGenericArguments().Select(Name)) + ">"
            : type.Name;
    }

    private static IEnumerable<string> Values()
    {
        return
        [
            "route on one machine: " + LinkProtocol.Route,
            "route for another machine: " + RemoteProtocol.Route,
            "number header: " + LinkProtocol.NumberHeader,
            "largest message on one machine: " + LinkProtocol.MaxMessageBytes,
            "largest message of the handshake: " + RemoteProtocol.MaxMessageBytes,
            "challenge bytes: " + RemoteProtocol.ChallengeBytes,
            "largest tap: " + RequestCommand.MaxBodyBytes,
            "largest settings change: " + SettingsCommand.MaxBodyBytes,
            "largest device body: " + DeviceCommand.MaxBodyBytes,
        ];
    }

    private static IEnumerable<string> Codes()
    {
        return
        [
            Line("purposes", RemotePurposes.All),
            Line("states", Constants(typeof(RemoteStates))),
            Line("tap actions", PrRules.Requests),
            Line("offered actions", PrActions.All),
            Line("roots", RootKinds.Names),
            Line("device actions", [DeviceCommand.Start, DeviceCommand.Register, DeviceCommand.Tap]),
            Line("link errors", LinkErrors.All),
            Line("tap errors", RequestErrors.All),
            Line("settings errors", SettingsErrors.All),
            Line("device errors", DeviceErrors.All),
            Line("handshake errors", RemoteErrors.All),
        ];
    }

    private static IEnumerable<string> Bodies()
    {
        return
        [
            .. PrRules.Requests.Select(action => Line("tap " + action, TapBody.KeysOf(action))),
            Line("tap " + TapBody.FaceIdKey, TapBody.FaceIdKeys),
            Line("tap " + TapBody.WaitingKey, TapBody.WaitingKeys),
            Line("settings", SettingsRules.FieldNames),
            Line("settings on Windows", SettingsRules.WindowsProgramKeys),
            Line("settings root", SettingsRules.RootFieldNames),
            Line("settings signed", SettingsBody.SignedKeys),
        ];
    }

    /// <summary>The signed texts of fixed samples; a tap's and a change's as their hash, which is what is signed. The
    /// link number is a fixed one: raising it alone changes no text here.</summary>
    private static IEnumerable<string> Signed()
    {
        Guid machine = new("00112233-4455-6677-8899-aabbccddeeff");
        PrRequest tap = LinkSamples.Request();
        WaitingMark mark = new()
        {
            Id = Challenge,
            TappedAt = new DateTimeOffset(2026, 12, 30, 8, 9, 10, 123, TimeSpan.Zero),
        };
        return
        [
            "worker: " + Encoding.UTF8.GetString(RemoteKeys.Text(RemotePurposes.Work, "mac.example.ts.net:443",
                "challenge", "key", "name", 7)).Replace("\n", "\\n", StringComparison.Ordinal),
            "tap: " + Hex(PasskeyRules.TapHash(tap with { Consent = false }, machine, Challenge)),
            "consent: " + Hex(PasskeyRules.TapHash(tap, machine, Challenge)),
            "waiting tap: " + Hex(PasskeyRules.WaitingTapHash(tap with { Consent = false }, machine, mark)),
            "waiting consent: " + Hex(PasskeyRules.WaitingTapHash(tap, machine, mark)),
            "settings: " + Hex(PasskeyRules.SettingsHash("{\"pollMinutes\":9}"u8.ToArray(), machine, Challenge)),
        ];
    }

    private static IEnumerable<string> Samples()
    {
        byte[] body = LinkSamples.RawBody;
        return
        [
            Json("ask", new LinkCall { Id = 1 }),
            Json("tap", new LinkCall
            {
                Id = 2, Request = new RequestCommand { Action = PrActions.Merge, Body = body },
            }),
            Json("change", new LinkCall { Id = 3, Settings = new SettingsCommand { Body = body, AllOff = true } }),
            Json("device", new LinkCall
            {
                Id = 4, Device = new DeviceCommand { Action = DeviceCommand.Register, Body = body },
            }),
            Json("state", new LinkAnswer { Id = 1, State = LinkSamples.State() }),
            Json("tap accepted", new LinkAnswer
            {
                Id = 2, Request = new RequestAnswer { Accepted = LinkSamples.Request() },
            }),
            Json("tap refused", new LinkAnswer { Id = 2, Request = new RequestAnswer { Error = RequestErrors.Stale } }),
            Json("change saved", new LinkAnswer
            {
                Id = 3,
                Settings = new SettingsAnswer { Saved = LinkSamples.Settings(), Roots = LinkSamples.Roots() },
            }),
            Json("change refused", new LinkAnswer
            {
                Id = 3, Settings = new SettingsAnswer { Error = SettingsErrors.Invalid, Fields = ["pollMinutes"] },
            }),
            Json("device challenge", new LinkAnswer
            {
                Id = 4, Device = new DeviceAnswer { Challenge = LinkSamples.Challenge(), RequestExpiresAt = At },
            }),
            Json("tap challenge", new LinkAnswer
            {
                Id = 4, Device = new DeviceAnswer { Tap = LinkSamples.TapChallenge() },
            }),
            Json("handshake challenge", new RemoteChallenge { Challenge = "AAEC" }),
            Json("handshake proof", new RemoteProof
            {
                Purpose = RemotePurposes.Pair, Key = "key", Name = "studio", Signature = "signature",
            }),
            Json("handshake news", new RemoteNews
            {
                State = RemoteStates.Code, Code = "00000001", Name = "studio", Error = RemoteErrors.BadProof,
            }),
            Json("handshake reply", new RemoteReply { Code = "00000001", Yes = true }),
        ];
    }

    private static DateTimeOffset At => new(2026, 12, 30, 8, 9, 10, TimeSpan.Zero);

    private static string Json<T>(string name, T message)
        where T : class
    {
        return name + ": " + Encoding.UTF8.GetString(LinkJson.Write(message));
    }

    private static string Hex(byte[] bytes)
    {
        return Convert.ToHexStringLower(bytes);
    }

    private static string Line(string name, IEnumerable<string> items)
    {
        return name + ": " + string.Join(", ", items.Order(StringComparer.Ordinal));
    }

    private static IEnumerable<string> Constants(Type type)
    {
        return type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!);
    }

    private static void Section(StringBuilder text, string name, IEnumerable<string> lines)
    {
        text.Append("# ").Append(name).Append('\n');
        foreach (string line in lines.Order(StringComparer.Ordinal))
        {
            text.Append(line).Append('\n');
        }

        text.Append('\n');
    }
}
