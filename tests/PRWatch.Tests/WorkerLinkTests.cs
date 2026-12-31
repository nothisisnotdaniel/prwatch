using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>The link between the page and the worker (<c>docs/worker-link.md</c>): its JSON form loses nothing, the
/// real worker behaves the same through it, and the worker makes every check itself. Each test has its own temp
/// folder, factory root, fake <c>job.py</c>, fake runner and clock.</summary>
[Collection("RequestWriter")]
public sealed class WorkerLinkTests
{
    private const string Sha = WatcherRig.ShaA;

    // --- AC-3, AC-7: the JSON form ---------------------------------------------------------------

    [Fact]
    public void State_ThroughJson_LosesNothing()
    {
        WorkerState state = LinkSamples.State();
        AssertNoDefault(state);
        WorkerState back = AssertRoundTrip(state);

        Assert.Equal(1234567, back.Status.LastPoll!.Value.Ticks % TimeSpan.TicksPerSecond);
        Assert.Equal(["Zeta", "alpha", "Émile"], back.Status.RootPolls.Keys);
        Assert.Equal(["game/Gamma-7", "game/Zeta-1", "game/alpha-2"], back.Status.Runs.Keys);
        Assert.Equal(["game/Zeta-1", "game/alpha-2"], back.Status.Taps.Keys);
        Assert.Equal(["Zeta", "alpha"], back.Status.RootErrors.Keys);
        Assert.Same(StringComparer.Ordinal, back.Status.RootPolls.KeyComparer);
        Assert.Same(StringComparer.Ordinal, back.Status.Runs.KeyComparer);
        Assert.Same(StringComparer.Ordinal, back.Status.Taps.KeyComparer);
        Assert.Same(StringComparer.Ordinal, back.Status.RootErrors.KeyComparer);
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>> usage =
            back.Status.Runs["game/Gamma-7"].ModelUsage!;
        Assert.Equal(["sonnet", "Haiku", "alpha"], usage.Keys);
        Assert.Equal(["outputTokens", "Zeta", "inputTokens"], usage["sonnet"].Keys);
        Assert.False(usage.ContainsKey("haiku"));
        Assert.False(usage["sonnet"].ContainsKey("zeta"));
        Assert.Equal(["quality", "cheap"], back.Roots.Claude.ReviewerModels.Keys);
    }

    [Fact]
    public void StateWithNullsAndEmptyMaps_ThroughJson_LosesNothing()
    {
        WorkerState state = new()
        {
            Status = Status.Initial with
            {
                Runs = Status.Initial.Runs.Add("claude/Alpha-1", new RunStatus()),
            },
            Settings = new Settings(),
            Ledger = [new LedgerEntry { StartedAt = DateTimeOffset.MaxValue }],
            Roots = new RootInfos { Claude = FactoryInfo.Empty, Game = FactoryInfo.Empty },
            ReviewsUnavailable = false,
            Devices = null,
            FaceId = false,
            WaitingSetup = null,
        };

        WorkerState back = AssertRoundTrip(state);

        Assert.Same(StringComparer.Ordinal, back.Status.Taps.KeyComparer);
        Assert.Null(back.Status.Runs["claude/Alpha-1"].ModelUsage);
    }

    [Fact]
    public void Commands_ThroughJson_KeepEveryByte()
    {
        RequestCommand request = new() { Action = PrActions.Merge, Body = LinkSamples.RawBody };
        SettingsCommand settings = new() { Body = LinkSamples.RawBody, AllOff = true };
        AssertNoDefault(request);
        AssertNoDefault(settings);
        DeviceCommand device = new() { Action = DeviceCommand.Register, Body = LinkSamples.RawBody };
        AssertNoDefault(device);

        Assert.Equal(LinkSamples.RawBody, AssertRoundTrip(device).Body);
        Assert.Equal(LinkSamples.RawBody, AssertRoundTrip(request).Body);
        SettingsCommand back = AssertRoundTrip(settings);
        Assert.Equal(LinkSamples.RawBody, back.Body);
        Assert.True(back.AllOff);
        Assert.False(AssertRoundTrip(new SettingsCommand { Body = [] }).AllOff);
        Assert.Empty(AssertRoundTrip(new SettingsCommand { Body = [] }).Body);
    }

    [Fact]
    public void Answers_ThroughJson_LoseNothing()
    {
        RequestAnswer request = new() { Accepted = LinkSamples.Request(), Error = RequestErrors.Stale };
        SettingsAnswer settings = new()
        {
            Saved = LinkSamples.Settings(),
            Roots = LinkSamples.Roots(),
            Error = SettingsErrors.Invalid,
            Fields = ["roots.claude.path", "pollMinutes"],
        };
        // Both sides of each answer are filled only here, so that no property can hide behind its default.
        AssertNoDefault(request);
        AssertNoDefault(settings);
        AssertRoundTrip(request);
        AssertRoundTrip(settings);
        DeviceAnswer device = new()
        {
            Challenge = LinkSamples.Challenge(),
            RequestExpiresAt = LinkSamples.Devices().RequestExpiresAt,
            Tap = LinkSamples.TapChallenge(),
            Error = DeviceErrors.NoAddress,
        };
        AssertNoDefault(device);
        AssertRoundTrip(device);
        AssertRoundTrip(new DeviceAnswer { Tap = LinkSamples.TapChallenge() });
        AssertRoundTrip(new DeviceAnswer { RequestExpiresAt = LinkSamples.Devices().RequestExpiresAt });
        foreach (string code in DeviceErrors.All)
        {
            AssertRoundTrip(new DeviceAnswer { Error = code });
        }

        AssertRoundTrip(new RequestAnswer { Accepted = LinkSamples.Request() });
        AssertRoundTrip(new SettingsAnswer { Saved = LinkSamples.Settings(), Roots = LinkSamples.Roots() });
        foreach (string code in RequestErrors.All)
        {
            AssertRoundTrip(new RequestAnswer { Error = code });
        }

        foreach (string code in SettingsErrors.All)
        {
            AssertRoundTrip(new SettingsAnswer { Error = code });
        }
    }

    [Fact]
    public void Messages_ThroughJson_LoseNothing()
    {
        AssertRoundTrip(new LinkCall { Id = long.MaxValue });
        AssertRoundTrip(new LinkCall
        {
            Id = 1,
            Request = new RequestCommand { Action = PrActions.Cancel, Body = LinkSamples.RawBody },
        });
        AssertRoundTrip(new LinkCall { Id = 2, Settings = new SettingsCommand { Body = LinkSamples.RawBody } });
        AssertRoundTrip(new LinkCall
        {
            Id = 6,
            Device = new DeviceCommand { Action = DeviceCommand.Register, Body = LinkSamples.RawBody },
        });
        AssertRoundTrip(new LinkAnswer { Id = 7, Device = new DeviceAnswer { Challenge = LinkSamples.Challenge() } });
        AssertRoundTrip(new LinkAnswer { Id = 3, State = LinkSamples.State() });
        AssertRoundTrip(new LinkAnswer { Id = 4, Request = new RequestAnswer { Accepted = LinkSamples.Request() } });
        AssertRoundTrip(new LinkAnswer
        {
            Id = 5,
            Settings = new SettingsAnswer { Saved = LinkSamples.Settings(), Roots = LinkSamples.Roots() },
        });
    }

    [Fact]
    public void Answer_FitsOnlyItsOwnKindOfCall()
    {
        LinkCall[] calls =
        [
            new() { Id = 1 },
            new() { Id = 1, Request = new RequestCommand { Action = PrActions.Merge, Body = [] } },
            new() { Id = 1, Settings = new SettingsCommand { Body = [] } },
            new() { Id = 1, Device = new DeviceCommand { Action = DeviceCommand.Start, Body = [] } },
        ];
        LinkAnswer[] answers =
        [
            new() { Id = 1, State = LinkSamples.State() },
            new() { Id = 1, Request = new RequestAnswer { Error = RequestErrors.Stale } },
            new() { Id = 1, Settings = new SettingsAnswer { Error = SettingsErrors.SaveFailed } },
            new() { Id = 1, Device = new DeviceAnswer { Error = DeviceErrors.SaveFailed } },
        ];
        for (int call = 0; call < calls.Length; call++)
        {
            for (int answer = 0; answer < answers.Length; answer++)
            {
                Assert.Equal(call == answer, answers[answer].Fits(calls[call]));
            }

            Assert.False(new LinkAnswer { Id = 1 }.Fits(calls[call]));
        }
    }

    [Fact]
    public void EveryTypeOfTheLink_IsRoundTrippedAbove()
    {
        HashSet<Type> crossing = [];
        foreach (MethodInfo method in typeof(IWorkerLink).GetMethods())
        {
            crossing.Add(method.ReturnType.GetGenericArguments().Single());
            crossing.UnionWith(method.GetParameters().Select(parameter => parameter.ParameterType));
        }

        Assert.Equal(
            new[]
            {
                typeof(DeviceAnswer), typeof(DeviceCommand), typeof(RequestAnswer), typeof(RequestCommand),
                typeof(SettingsAnswer), typeof(SettingsCommand), typeof(WorkerState),
            },
            crossing.OrderBy(type => type.Name, StringComparer.Ordinal));
    }

    [Fact]
    public void DefaultCheck_FindsAPropertyLeftAtItsDefault()
    {
        WorkerState state = LinkSamples.State();
        WorkerState missing = state with { Settings = state.Settings with { PollMinutes = new Settings().PollMinutes } };

        Assert.Equal(["WorkerState.Settings.PollMinutes"], Defaults(missing));
    }

    [Theory]
    [InlineData("{\"body\":\"\",\"extra\":1}")]
    [InlineData("{\"body\":\"\",\"body\":\"\"}")]
    [InlineData("{\"Body\":\"\"}")]
    [InlineData("{\"body\":null}")]
    [InlineData("{}")]
    [InlineData("null")]
    public void Read_IsStrict(string json)
    {
        Assert.Throws<JsonException>(() => LinkJson.Read<SettingsCommand>(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void ApiForm_OfAStateThroughTheLink_IsTheSame_WithMilliseconds()
    {
        WorkerState state = LinkSamples.State();
        WorkerState back = LinkJson.Read<WorkerState>(LinkJson.Write(state));

        string api = JsonSerializer.Serialize(back.Status, PrWatchJson.Options);

        Assert.Equal(JsonSerializer.Serialize(state.Status, PrWatchJson.Options), api);
        Assert.StartsWith("{\"lastPoll\":\"2026-11-26T09:05:00.123Z\"", api, StringComparison.Ordinal);
    }

    // --- AC-8: the real worker through the JSON form ---------------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task ReviewTapAndSettingsChange_ThroughJson_EndAsOverTheDirectLink()
    {
        IReadOnlyDictionary<string, string> direct = await TapAndChange(throughJson: false);
        IReadOnlyDictionary<string, string> json = await TapAndChange(throughJson: true);

        Assert.Equal(direct, json);
        Assert.Contains("\"action\":\"review\"", direct["request.json"].Replace(" ", "", StringComparison.Ordinal),
            StringComparison.Ordinal);
        using JsonDocument status = JsonDocument.Parse(json["status.json"]);
        Assert.Equal("review", status.RootElement.GetProperty("taps").GetProperty("claude/Alpha-1")
            .GetProperty("action").GetString());
        using JsonDocument settings = JsonDocument.Parse(json[SettingsStore.FileName]);
        Assert.Equal(9, settings.RootElement.GetProperty("pollMinutes").GetInt32());
    }

    /// <summary>Taps Review on Alpha-1 and changes the settings over the API, and returns every file written and
    /// every answer, with the test's own folder replaced.</summary>
    private static async Task<IReadOnlyDictionary<string, string>> TapAndChange(bool throughJson)
    {
        using PrWatchFactory factory = CreateHost(out string root);
        JsonLink? link = null;
        if (throughJson)
        {
            Action<IServiceCollection> before = factory.TestServices!;
            factory.TestServices = services =>
            {
                before(services);
                services.AddSingleton<IWorkerLink>(provider =>
                    link = new JsonLink(ActivatorUtilities.CreateInstance<WorkerLink>(provider)));
            };
        }

        using HttpClient client = factory.CreateTokenClient();
        SeedPr(factory);
        Dictionary<string, string> seen = new(StringComparer.Ordinal);
        seen["tap"] = await Post(client, PrWatchApp.ReviewRoute, Encoding.UTF8.GetString(Tap("Alpha")));
        seen["change"] = await Post(client, PrWatchApp.SettingsRoute, "{\"pollMinutes\":9}");
        foreach (string route in new[]
        {
            PrWatchApp.StatusRoute, PrWatchApp.PrsRoute, PrWatchApp.SettingsRoute, PrWatchApp.LimitsRoute,
        })
        {
            seen[route] = await client.GetStringAsync(route);
        }

        seen["request.json"] = await File.ReadAllTextAsync(
            Path.Combine(root, "factory", "prs", "Alpha-1", RequestWriter.FileName));
        seen["status.json"] = await File.ReadAllTextAsync(Path.Combine(factory.DataFolder, StatusStore.FileName));
        seen[SettingsStore.FileName] = await File.ReadAllTextAsync(
            Path.Combine(factory.DataFolder, SettingsStore.FileName));
        Assert.Equal(throughJson ? 6 : 0, link?.Calls ?? 0);
        string folder = JsonEncodedText.Encode(factory.TempFolder).ToString();
        return seen.ToDictionary(item => item.Key,
            item => item.Value.Replace(folder, "<temp>", StringComparison.Ordinal), StringComparer.Ordinal);
    }

    private static async Task<string> Post(HttpClient client, string route, string body)
    {
        using StringContent content = new(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(route, content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    // --- AC-9: the worker checks every command itself --------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("over-cap")]
    [InlineData("malformed")]
    [InlineData("not-utf8")]
    [InlineData("duplicate-key")]
    [InlineData("unknown-project")]
    [InlineData("unknown-action")]
    public async Task RequestCalledDirectly_WithABadBody_IsRefused_AndWritesNothing(string rule)
    {
        using PrWatchFactory factory = CreateHost(out string root);
        using HttpClient client = factory.CreateTokenClient();
        SeedPr(factory);
        string before = TestFactoryRoot.Hash(root);
        byte[] valid = Tap("Alpha");
        byte[] body = rule switch
        {
            "over-cap" => [.. valid, .. Spaces(RequestCommand.MaxBodyBytes + 1 - valid.Length)],
            "malformed" => "{not json"u8.ToArray(),
            "not-utf8" => LinkSamples.RawBody,
            "duplicate-key" => [.. "{\"root\":\"claude\","u8, .. valid.AsSpan(1)],
            "unknown-project" => Tap("Gamma"),
            "unknown-action" => valid,
            _ => throw new ArgumentException(rule),
        };

        RequestAnswer answer = await factory.Services.GetRequiredService<IWorkerLink>().SubmitRequestAsync(
            new RequestCommand { Action = rule == "unknown-action" ? "approve" : PrActions.Review, Body = body });

        Assert.Equal(new RequestAnswer { Error = RequestErrors.Invalid }, answer);
        Assert.Equal(before, TestFactoryRoot.Hash(root));
        Status status = factory.Services.GetRequiredService<StatusStore>().Current;
        Assert.Empty(status.Taps);
        Assert.Null(status.Prs.Single().Request);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task RequestCalledDirectly_AtTheCap_IsAccepted()
    {
        using PrWatchFactory factory = CreateHost(out string root);
        using HttpClient client = factory.CreateTokenClient();
        SeedPr(factory);
        byte[] valid = Tap("Alpha");

        RequestAnswer answer = await factory.Services.GetRequiredService<IWorkerLink>().SubmitRequestAsync(
            new RequestCommand
            {
                Action = PrActions.Review,
                Body = [.. valid, .. Spaces(RequestCommand.MaxBodyBytes - valid.Length)],
            });

        Assert.Null(answer.Error);
        Assert.Equal("Alpha", answer.Accepted!.Project);
        Assert.True(File.Exists(Path.Combine(root, "factory", "prs", "Alpha-1", RequestWriter.FileName)));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("over-cap", "")]
    [InlineData("malformed", "")]
    [InlineData("not-utf8", "")]
    [InlineData("unknown-project", "roots.claude.projects")]
    public async Task SettingsCalledDirectly_WithABadBody_AreRefused_AndNothingIsSaved(string rule, string field)
    {
        using PrWatchFactory factory = CreateHost(out _);
        using HttpClient client = factory.CreateTokenClient();
        SettingsStore store = factory.Services.GetRequiredService<SettingsStore>();
        Settings before = store.Current;
        byte[] valid = "{\"pollMinutes\":9}"u8.ToArray();
        byte[] body = rule switch
        {
            "over-cap" => [.. valid, .. Spaces(SettingsCommand.MaxBodyBytes + 1 - valid.Length)],
            "malformed" => "{not json"u8.ToArray(),
            "not-utf8" => LinkSamples.RawBody,
            "unknown-project" => "{\"roots\":{\"claude\":{\"projects\":[\"Gamma\"]}}}"u8.ToArray(),
            _ => throw new ArgumentException(rule),
        };

        SettingsAnswer answer = await factory.Services.GetRequiredService<IWorkerLink>().ChangeSettingsAsync(
            new SettingsCommand { Body = body });

        Assert.Equal(SettingsErrors.Invalid, answer.Error);
        Assert.Equal(field.Length == 0 ? [] : [field], answer.Fields);
        Assert.Null(answer.Saved);
        Assert.Null(answer.Roots);
        Assert.Same(before, store.Current);
        Assert.False(File.Exists(Path.Combine(factory.DataFolder, SettingsStore.FileName)));
    }

    /// <summary>Job 1083, AC-5: a local body that names a path is refused, whatever its value and whatever is beside it, and
    /// changes nothing.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("{\"claudePath\":null}")]
    [InlineData("{\"claudePath\":5,\"claudePath\":null}")]
    [InlineData("{\"pollMinutes\":9,\"claudePath\":\"/bin/sh\"}")]
    [InlineData("{\"pollMinutes\":0,\"evil\":1,\"claudePath\":\"/bin/sh\"}")]
    [InlineData("{\"enabled\":false,\"claudePath\":null}")]
    [InlineData("{\"roots\":{\"claude\":{\"path\":null}}}")]
    [InlineData("{\"roots\":{\"claude\":{\"path\":\"{root}\"}}}")]
    [InlineData("{\"roots\":{\"game\":{\"path\":\"{root}\",\"projects\":[\"Alpha\"]}}}")]
    [InlineData("{\"roots\":{\"claude\":{\"path\":\"{root}\"},\"claude\":{}}}")]
    [InlineData("{\"roots\":{\"claude\":{\"path\":\"{root}\"}},\"roots\":{}}")]
    [InlineData("{\"roots\":{\"claude\":{\"p\\u0061th\":\"{root}\"}}}")]
    [InlineData("{\"cl\\u0061udePath\":\"/bin/sh\"}")]
    [InlineData("{\"roots\":{\"wood\":{\"path\":\"{root}\"}}}")]
    public async Task ALocalBodyThatNamesAPath_IsRefused_AndNothingChanges(string template)
    {
        using PrWatchFactory factory = CreateHost(out string root);
        string file = Path.Combine(factory.CreateDataFolder(), SettingsStore.FileName);
        await File.WriteAllTextAsync(file, "{\"roots\":{\"claude\":{\"path\":" + JsonSerializer.Serialize(root) + "}}}");
        byte[] bytes = await File.ReadAllBytesAsync(file);
        using HttpClient client = factory.CreateTokenClient();
        SettingsStore store = factory.Services.GetRequiredService<SettingsStore>();
        StatusStore status = factory.Services.GetRequiredService<StatusStore>();
        status.Update(before => before with { Login = before.Login with { State = LoginStatus.NeedsLogin } });
        Settings settings = store.Current;
        byte[] body = Encoding.UTF8.GetBytes(template.Replace("{root}",
            JsonEncodedText.Encode(root).ToString(), StringComparison.Ordinal));

        SettingsAnswer answer = await factory.Services.GetRequiredService<IWorkerLink>().ChangeSettingsAsync(
            new SettingsCommand { Body = body });

        Assert.Equal(SettingsErrors.PathsOnlyOnMachine, answer.Error);
        Assert.Empty(answer.Fields);
        Assert.Null(answer.Saved);
        Assert.Same(settings, store.Current);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file));
        Assert.Equal(LoginStatus.NeedsLogin, status.Current.Login.State);
    }

    /// <summary>Job 1083, AC-6: a change that nobody gave an origin counts as remote, as does a body over the cap or with
    /// invalid UTF-16 in it.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task AChangeWithoutAnOrigin_CountsAsRemote()
    {
        using PrWatchFactory factory = CreateHost(out _);
        using HttpClient client = factory.CreateTokenClient();
        SettingsStore store = factory.Services.GetRequiredService<SettingsStore>();
        WorkerLink link = ActivatorUtilities.CreateInstance<WorkerLink>(factory.Services);
        Settings before = store.Current;

        foreach (byte[] body in new[]
        {
            "{\"pollMinutes\":9}"u8.ToArray(), "{\"\\ud800\":false}"u8.ToArray(), LinkSamples.RawBody,
            [.. "{\"enabled\":false}"u8, .. Spaces(SettingsCommand.MaxBodyBytes)],
        })
        {
            SettingsAnswer refused = await link.ChangeSettingsAsync(new SettingsCommand { Body = body });
            Assert.Equal(SettingsErrors.RemoteSettings, refused.Error);
        }

        Assert.Same(before, store.Current);
        Assert.Equal(SettingsErrors.Invalid, (await link.ChangeSettingsAsync(
            new SettingsCommand { Body = "{\"\\ud800\":1}"u8.ToArray() }, TapOrigin.Local)).Error);
        Assert.NotNull((await link.ChangeSettingsAsync(
            new SettingsCommand { Body = "{\"enabled\":false}"u8.ToArray() })).Saved);
    }

    // --- helpers ---------------------------------------------------------------------------------

    private static PrWatchFactory CreateHost(out string root)
    {
        PrWatchFactory factory = new();
        root = TestFactoryRoot.Create(factory.TempFolder);
        FakeJobPy.Write(root, Path.Combine(factory.TempFolder, "poll-calls.jsonl"));
        factory.FactoryRoot = root;
        factory.TestServices = services => services.AddSingleton<IReviewRunner>(new FakeReviewRunner());
        return factory;
    }

    private static void SeedPr(PrWatchFactory factory)
    {
        factory.Services.GetRequiredService<StatusStore>().Update(status => status with
        {
            Prs = [new PrStatus
            {
                Project = "Alpha",
                Number = 1,
                Title = "Größe",
                Author = "émile",
                HeadSha = Sha,
                HeadSeenAt = factory.Clock.GetUtcNow(),
                Trusted = false,
            }],
        });
    }

    private static byte[] Tap(string project)
    {
        JsonObject body = new()
        {
            ["root"] = "claude",
            ["project"] = project,
            ["number"] = 1,
            ["headSha"] = Sha,
            ["consent"] = true,
        };
        return Encoding.UTF8.GetBytes(body.ToJsonString());
    }

    private static byte[] Spaces(int count)
    {
        return [.. Enumerable.Repeat((byte)' ', count)];
    }

    private static T AssertRoundTrip<T>(T value)
        where T : class
    {
        T back = LinkJson.Read<T>(LinkJson.Write(value));
        Assert.NotSame(value, back);
        Assert.Equal(Dump(value), Dump(back));
        return back;
    }

    private static void AssertNoDefault(object value)
    {
        Assert.Empty(Defaults(value));
    }

    /// <summary>One line per value in <paramref name="value"/>'s graph: its path and the value to the last tick or
    /// digit, maps in their own key order.</summary>
    private static IReadOnlyList<string> Dump(object value)
    {
        List<string> lines = [];
        Walk(value, value.GetType().Name, (path, item, _) => lines.Add(path + " = " + Text(item)));
        return lines;
    }

    /// <summary>The paths of the properties in <paramref name="value"/>'s graph that have the value the JSON reader
    /// would leave there if the property were lost: the one of a new instance.</summary>
    private static IReadOnlyList<string> Defaults(object value)
    {
        List<string> paths = [];
        Walk(value, value.GetType().Name, (path, item, unset) =>
        {
            // A record that is there is judged by its own properties, which follow.
            bool isRecord = item is not null && item.GetType().Assembly == typeof(Status).Assembly;
            if (!isRecord && unset is not null && Text(item) == Text(unset.Value.Value))
            {
                paths.Add(path);
            }
        });
        return paths;
    }

    /// <summary>Visits every property, list item and map entry; a property comes with its value in a new
    /// instance.</summary>
    private static void Walk(object? value, string path, Action<string, object?, (object? Value, bool)?> visit,
        (object? Value, bool)? unset = null)
    {
        visit(path, value, unset);
        if (value is null or string or byte[] || value.GetType().IsPrimitive || value is DateTimeOffset or Guid)
        {
            return;
        }

        if (value is IEnumerable items)
        {
            int index = 0;
            foreach (object item in items)
            {
                Type type = item.GetType();
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                {
                    string key = (string)type.GetProperty("Key")!.GetValue(item)!;
                    Walk(type.GetProperty("Value")!.GetValue(item), path + "[" + index + ":" + key + "]", visit);
                }
                else
                {
                    Walk(item, path + "[" + index + "]", visit);
                }

                index++;
            }

            return;
        }

        Assert.Same(typeof(Status).Assembly, value.GetType().Assembly);
        object empty = value.GetType().GetConstructor(Type.EmptyTypes) is { } constructor
            ? constructor.Invoke(null)
            : RuntimeHelpers.GetUninitializedObject(value.GetType());
        foreach (PropertyInfo property in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Walk(property.GetValue(value), path + "." + property.Name, visit, (property.GetValue(empty), true));
        }
    }

    /// <summary>A leaf's exact text; a list or map gives its item count, a record its type.</summary>
    private static string Text(object? value)
    {
        return value switch
        {
            null => "null",
            string text => "\"" + text + "\"",
            byte[] bytes => "bytes " + Convert.ToHexString(bytes),
            DateTimeOffset time => time.Ticks.ToString(CultureInfo.InvariantCulture) + "+" + time.Offset.Ticks,
            Guid id => id.ToString("D"),
            double number => number.ToString("R", CultureInfo.InvariantCulture),
            IFormattable number when value.GetType().IsPrimitive => number.ToString(null, CultureInfo.InvariantCulture),
            bool flag => flag ? "true" : "false",
            IEnumerable items => "items " + items.Cast<object>().Count().ToString(CultureInfo.InvariantCulture),
            _ => value.GetType().Name,
        };
    }

    /// <summary>The link as #117 will use it: every command and every answer goes through its JSON form.</summary>
    private sealed class JsonLink : IWorkerLink
    {
        private readonly ITapLink worker;

        private int calls;

        public JsonLink(ITapLink worker)
        {
            this.worker = worker;
        }

        public int Calls => Volatile.Read(ref calls);

        public async Task<WorkerState> GetStateAsync()
        {
            return Cross(await worker.GetStateAsync());
        }

        public async Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
        {
            return Cross(await worker.SubmitRequestAsync(
                LinkJson.Read<RequestCommand>(LinkJson.Write(command)), TapOrigin.Local));
        }

        public async Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
        {
            return Cross(await worker.ChangeSettingsAsync(
                LinkJson.Read<SettingsCommand>(LinkJson.Write(command)), TapOrigin.Local));
        }

        public async Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
        {
            return Cross(await worker.RegisterDeviceAsync(LinkJson.Read<DeviceCommand>(LinkJson.Write(command))));
        }

        private T Cross<T>(T answer)
            where T : class
        {
            Interlocked.Increment(ref calls);
            return LinkJson.Read<T>(LinkJson.Write(answer));
        }
    }
}
