using System.Collections.Immutable;
using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace PRWatch.Tests;

/// <summary><c>GET /api/status</c> and <c>status.json</c>: the initial state, updates through
/// <see cref="StatusStore"/>, concurrent updates, symlinks and loading at start.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class StatusTests
{
    private const string Route = "/api/status";

    private const string Initial =
        "{\"lastPoll\":null,\"rootPolls\":{},\"runs\":{},\"taps\":{},\"prs\":[],\"skipped\":[],\"pick\":null,"
        + "\"brake\":{\"holding\":false,\"reason\":null,\"until\":null},"
        + "\"login\":{\"state\":\"unknown\",\"credentialExpiresAt\":null,\"expiresSoon\":false},"
        + "\"planUsage\":null,\"updateLock\":null,\"lastError\":null,\"rootErrors\":{}}";

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_OnAFreshHost_IsTheInitialStatus()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = await Start(factory);

        using HttpResponseMessage response = await client.GetAsync(Route);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Initial, await response.Content.ReadAsStringAsync());
        Assert.False(File.Exists(StatusFile(factory)));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Update_ShowsInTheRoute_WithUtcTimesFromTheClock()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = await Start(factory);
        StatusStore store = factory.Services.GetRequiredService<StatusStore>();
        DateTimeOffset now = factory.Clock.GetUtcNow();

        store.Update(status => status with
        {
            LastPoll = now,
            Runs = status.Runs.SetItem("claude/Alpha-12", new RunStatus
            {
                HeadSha = "abc123",
                StartedAt = now.AddMinutes(-3).ToOffset(TimeSpan.FromHours(2)),
                EndedAt = now,
                ExitCode = 0,
                Result = "clean",
            }),
            Brake = new BrakeStatus { Holding = true, Reason = "runs_per_hour", Until = now.AddHours(1) },
            Login = new LoginStatus { State = LoginStatus.Ok, CredentialExpiresAt = now.AddDays(30) },
        });
        string body = await client.GetStringAsync(Route);

        Assert.Equal(
            "{\"lastPoll\":\"2026-11-26T10:00:00.000Z\",\"rootPolls\":{},\"runs\":{\"claude/Alpha-12\":{\"root\":\"claude\",\"headSha\":\"abc123\","
            + "\"startedAt\":\"2026-11-26T09:57:00.000Z\",\"request\":null,\"endedAt\":\"2026-11-26T10:00:00.000Z\",\"exitCode\":0,"
            + "\"result\":\"clean\",\"costUsd\":null,\"isError\":null,\"modelUsage\":null,"
            + "\"failed\":null,\"retried\":false,\"reason\":null}},\"taps\":{},\"prs\":[],\"skipped\":[],\"pick\":null,\"brake\":{\"holding\":true,\"reason\":\"runs_per_hour\","
            + "\"until\":\"2026-11-26T11:00:00.000Z\"},\"login\":{\"state\":\"ok\","
            + "\"credentialExpiresAt\":\"2026-12-26T10:00:00.000Z\",\"expiresSoon\":false},\"planUsage\":null,"
            + "\"updateLock\":null,\"lastError\":null,\"rootErrors\":{}}",
            body);
        using JsonDocument file = JsonDocument.Parse(File.ReadAllBytes(StatusFile(factory)));
        Assert.Equal("2026-11-26T10:00:00.000Z", file.RootElement.GetProperty("lastPoll").GetString());
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task FiftyParallelUpdates_LoseNothing_InMemoryOrInTheFile()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = await Start(factory);
        StatusStore store = factory.Services.GetRequiredService<StatusStore>();

        Task[] updates = [.. Enumerable.Range(1, 50).Select(number => Task.Run(() => store.Update(status => status with
        {
            Runs = status.Runs.SetItem("claude/Alpha-" + number, new RunStatus { ExitCode = number }),
        })))];
        await Task.WhenAll(updates);

        Assert.Equal(50, store.Current.Runs.Count);
        using JsonDocument file = JsonDocument.Parse(File.ReadAllBytes(StatusFile(factory)));
        Assert.Equal(50, file.RootElement.GetProperty("runs").EnumerateObject().Count());
        using JsonDocument route = JsonDocument.Parse(await client.GetStringAsync(Route));
        Assert.Equal(50, route.RootElement.GetProperty("runs").EnumerateObject().Count());
        Assert.Equal(JsonValueKind.Null, route.RootElement.GetProperty("lastError").ValueKind);
        Assert.Empty(Directory.EnumerateFiles(factory.DataFolder, "*.tmp"));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task SymlinkedStatusFile_IsNotWrittenThrough_AndTheStatusKeepsWorkingInMemory()
    {
        using PrWatchFactory factory = new();
        string outside = Path.Combine(factory.TempFolder, "outside.json");
        File.WriteAllText(outside, "keep me\n");
        byte[] before = File.ReadAllBytes(outside);
        File.CreateSymbolicLink(Path.Combine(factory.CreateDataFolder(), "status.json"), outside);
        using HttpClient client = await Start(factory);
        StatusStore store = factory.Services.GetRequiredService<StatusStore>();

        store.Update(status => status with { LastPoll = factory.Clock.GetUtcNow() });
        using JsonDocument body = JsonDocument.Parse(await client.GetStringAsync(Route));

        Assert.Equal(before, File.ReadAllBytes(outside));
        Assert.Equal("2026-11-26T10:00:00.000Z", body.RootElement.GetProperty("lastPoll").GetString());
        JsonElement error = body.RootElement.GetProperty("lastError");
        Assert.Equal("status_write_failed", error.GetProperty("code").GetString());
        Assert.Equal("2026-11-26T10:00:00.000Z", error.GetProperty("at").GetString());
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task ExistingValidFile_IsLoadedAtStart()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-status-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (PrWatchFactory first = new(folder, ownsFolder: false))
            {
                using HttpClient client = await Start(first);
                first.Services.GetRequiredService<StatusStore>().Update(status => status with
                {
                    LastPoll = first.Clock.GetUtcNow(),
                    Runs = status.Runs.SetItem("claude/factory-7", new RunStatus { HeadSha = "def", ExitCode = 1 }),
                });
            }

            using PrWatchFactory second = new(folder, ownsFolder: false);
            using HttpClient again = await Start(second);
            using JsonDocument body = JsonDocument.Parse(await again.GetStringAsync(Route));

            Assert.Equal("2026-11-26T10:00:00.000Z", body.RootElement.GetProperty("lastPoll").GetString());
            JsonElement run = body.RootElement.GetProperty("runs").GetProperty("claude/factory-7");
            Assert.Equal("def", run.GetProperty("headSha").GetString());
            Assert.Equal(1, run.GetProperty("exitCode").GetInt32());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("{not json")]
    [InlineData("{\"login\":{\"state\":\"maybe\"}}")]
    [InlineData("{\"surprise\":1}")]
    public async Task InvalidFile_IsIgnoredAtStart(string content)
    {
        using PrWatchFactory factory = new();
        File.WriteAllText(Path.Combine(factory.CreateDataFolder(), "status.json"), content);
        using HttpClient client = await Start(factory);

        Assert.Equal(Initial, await client.GetStringAsync(Route));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("\"x\"", false)]
    [InlineData("null", false)]
    [InlineData("\"runs_per_hour\"", true)]
    public void BrakeWithAnUnknownReason_LoadsAsNotHolding(string reason, bool kept)
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "status.json"),
                "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\",\"brake\":{\"holding\":true,\"reason\":" + reason
                + ",\"until\":\"2026-11-26T11:00:00.000Z\"}}");

            Status loaded = new StatusStore(folder, new FakeClock(FakeClock.DefaultNow)).Current;

            Assert.Equal(FakeClock.DefaultNow.AddHours(-1), loaded.LastPoll);
            Assert.Equal(kept
                ? new BrakeStatus
                {
                    Holding = true,
                    Reason = TokenBrake.RunsPerHour,
                    Until = FakeClock.DefaultNow.AddHours(1),
                }
                : new BrakeStatus(), loaded.Brake);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void OldShapeFile_WithoutStageTestsOrMergeable_LoadsWithNulls()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "status.json"),
                "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\",\"prs\":[{\"project\":\"Alpha\",\"number\":4,"
                + "\"title\":\"T\",\"author\":\"a\",\"url\":null,\"headSha\":\"" + new string('a', 40) + "\","
                + "\"headSeenAt\":\"2026-11-26T08:00:00.000Z\",\"trusted\":false,\"request\":null,"
                + "\"round\":{\"k\":1,\"headSha\":\"" + new string('a', 40) + "\",\"current\":true,\"clean\":false}}]}");

            Status loaded = new StatusStore(folder, new FakeClock(FakeClock.DefaultNow)).Current;

            PrStatus pr = Assert.Single(loaded.Prs);
            Assert.Equal(4, pr.Number);
            Assert.Null(pr.Stage);
            Assert.NotNull(pr.Round);
            Assert.Null(pr.Round.Tests);
            Assert.Null(pr.Round.Mergeable);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("\"stage\":\"open\"", "")]
    [InlineData("", ",\"tests\":\"skipped\"")]
    public void StoredPrs_WithAnUnknownStageOrTests_LoadAsEmpty(string stage, string tests)
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string head = new('a', 40);
            File.WriteAllText(Path.Combine(folder, "status.json"),
                "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\",\"prs\":[{\"project\":\"Alpha\",\"number\":4,"
                + "\"title\":\"T\",\"author\":\"a\",\"url\":null,\"headSha\":\"" + head + "\","
                + "\"headSeenAt\":\"2026-11-26T08:00:00.000Z\",\"trusted\":false,\"request\":null,"
                + (stage.Length > 0 ? stage + "," : "")
                + "\"round\":{\"k\":1,\"headSha\":\"" + head + "\",\"current\":true,\"clean\":false" + tests + "}}]}");

            Status loaded = new StatusStore(folder, new FakeClock(FakeClock.DefaultNow)).Current;

            Assert.Empty(loaded.Prs);
            Assert.Equal(FakeClock.DefaultNow.AddHours(-1), loaded.LastPoll);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- job 449: runs with their request and the taps -------------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void RunAndTap_SurviveARestart()
    {
        using TempFolder folder = new();
        string head = new('a', 40);
        DateTimeOffset at = FakeClock.DefaultNow.AddMinutes(-20);
        StatusStore store = new(folder.Path, new FakeClock(FakeClock.DefaultNow));
        store.Update(status => status with
        {
            Runs = status.Runs.SetItem("claude/Alpha-4", new RunStatus { HeadSha = head, StartedAt = at, Request = "merge" }),
            Taps = status.Taps.SetItem("claude/Alpha-4", new TapStatus { Action = "merge", HeadSha = head, At = at }),
        });

        Status loaded = new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current;

        Assert.Equal("merge", loaded.Runs["claude/Alpha-4"].Request);
        Assert.Equal(new TapStatus { Action = "merge", HeadSha = head, At = at }, Assert.Single(loaded.Taps).Value);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("bad-sha")]
    [InlineData("unknown-action")]
    [InlineData("missing-action")]
    [InlineData("null-tap")]
    [InlineData("bad-key")]
    [InlineData("bad-time")]
    [InlineData("too-many")]
    [InlineData("array")]
    [InlineData("string")]
    [InlineData("extra-field")]
    public void InvalidTaps_LoadAsEmpty_AndKeepRunsAndPrs(string how)
    {
        using TempFolder folder = new();
        string head = new('a', 40);
        string Tap(string action, string sha, string at = "2026-11-26T09:00:00.000Z") =>
            "{\"action\":\"" + action + "\",\"headSha\":\"" + sha + "\",\"at\":\"" + at + "\"}";
        string taps = how switch
        {
            "bad-sha" => "{\"Alpha-4\":" + Tap("review", head.ToUpperInvariant()) + "}",
            "unknown-action" => "{\"Alpha-4\":" + Tap("consent", head) + "}",
            "missing-action" => "{\"Alpha-4\":{\"headSha\":\"" + head + "\",\"at\":\"2026-11-26T09:00:00.000Z\"}}",
            "null-tap" => "{\"Alpha-4\":null}",
            "bad-key" => "{\"Alpha-0\":" + Tap("review", head) + "}",
            "bad-time" => "{\"Alpha-4\":" + Tap("review", head, "yesterday") + "}",
            "too-many" => "{" + string.Join(",", Enumerable.Range(1, StatusStore.MaxStoredPrs + 1)
                .Select(n => "\"Alpha-" + n + "\":" + Tap("review", head))) + "}",
            "array" => "[" + Tap("review", head) + "]",
            "string" => "\"Alpha-4\"",
            _ => "{\"Alpha-4\":{\"action\":\"review\",\"headSha\":\"" + head
                + "\",\"at\":\"2026-11-26T09:00:00.000Z\",\"x\":1}}",
        };
        File.WriteAllText(Path.Combine(folder.Path, "status.json"),
            "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\","
            + "\"runs\":{\"Alpha-4\":{\"headSha\":\"" + head + "\",\"startedAt\":\"2026-11-26T09:00:00.000Z\","
            + "\"request\":\"review\"}},"
            + "\"taps\":" + taps + ","
            + "\"prs\":[{\"project\":\"Alpha\",\"number\":4,"
            + "\"title\":\"T\",\"author\":\"a\",\"url\":null,\"headSha\":\"" + head + "\","
            + "\"headSeenAt\":\"2026-11-26T08:00:00.000Z\",\"trusted\":false,\"request\":\"review\","
            + "\"requestUnused\":true,\"round\":null}]}");

        Status loaded = new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current;

        Assert.Empty(loaded.Taps);
        Assert.Equal("review", loaded.Runs["claude/Alpha-4"].Request);
        PrStatus pr = Assert.Single(loaded.Prs);
        Assert.True(pr.RequestUnused);
        Assert.Null(pr.Waiting);
        Assert.Equal(FakeClock.DefaultNow.AddHours(-1), loaded.LastPoll);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void ARunWithAnUnknownRequest_IsDropped()
    {
        using TempFolder folder = new();
        string head = new('a', 40);
        File.WriteAllText(Path.Combine(folder.Path, "status.json"),
            "{\"runs\":{\"Alpha-4\":{\"headSha\":\"" + head + "\",\"request\":\"consent\"},"
            + "\"Alpha-5\":{\"headSha\":\"" + head + "\",\"request\":null}}}");

        Status loaded = new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current;

        Assert.Equal(["claude/Alpha-5"], loaded.Runs.Keys);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Store_KeepsRunKeysInOrdinalOrder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            StatusStore store = new(folder, new FakeClock(FakeClock.DefaultNow));
            foreach (string key in new[] { "game/Alpha-1", "claude/beta-1", "claude/Alpha-2", "claude/alpha-10" })
            {
                store.Update(status => status with { Runs = status.Runs.SetItem(key, new RunStatus()) });
            }

            StatusStore reloaded = new(folder, new FakeClock(FakeClock.DefaultNow));

            ImmutableArray<string> expected = ["claude/Alpha-2", "claude/alpha-10", "claude/beta-1", "game/Alpha-1"];
            Assert.Equal(expected, store.Current.Runs.Keys);
            Assert.Equal(expected, reloaded.Current.Runs.Keys);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- job 573: a status file of the one-root shape --------------------------------------------------------

    /// <summary>AC-11: a status file of the shape before roots (keys <c>&lt;project&gt;-&lt;n&gt;</c>, entries without
    /// <c>root</c>) loads with every entry as root <c>claude</c>, losing no run, tap or reason; the run without
    /// <c>endedAt</c> is marked <c>stopped</c> at start.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task OldShapeFile_LoadsEveryEntryAsClaude_AndMarksTheOpenRunStopped()
    {
        using PrWatchFactory factory = new();
        string head = new('a', 40);
        string old = "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\","
            + "\"runs\":{\"Alpha-4\":{\"headSha\":\"" + head + "\",\"startedAt\":\"2026-11-26T09:00:00.000Z\","
            + "\"request\":\"review\"},"
            + "\"factory-2\":{\"headSha\":\"" + head + "\",\"startedAt\":\"2026-11-26T08:00:00.000Z\","
            + "\"endedAt\":\"2026-11-26T08:10:00.000Z\",\"exitCode\":0,\"result\":\"ok\",\"reason\":\"Kept reason\"}},"
            + "\"taps\":{\"Alpha-4\":{\"action\":\"merge\",\"headSha\":\"" + head + "\",\"at\":\"2026-11-26T09:00:00.000Z\"}},"
            + "\"prs\":[{\"project\":\"Alpha\",\"number\":4,\"title\":\"T\",\"author\":\"a\",\"url\":null,"
            + "\"headSha\":\"" + head + "\",\"headSeenAt\":\"2026-11-26T08:00:00.000Z\",\"trusted\":true,"
            + "\"request\":null,\"requestUnused\":false,\"round\":null}],"
            + "\"skipped\":[{\"project\":\"Beta\",\"reason\":\"no_remote\"}],"
            + "\"pick\":{\"project\":\"Alpha\",\"number\":4,\"headSha\":\"" + head + "\",\"at\":\"2026-11-26T09:00:00.000Z\"}}";
        File.WriteAllText(Path.Combine(factory.CreateDataFolder(), "status.json"), old);
        using HttpClient client = await Start(factory);

        using JsonDocument body = JsonDocument.Parse(await client.GetStringAsync(Route));

        JsonElement status = body.RootElement;
        Assert.Equal(["claude/Alpha-4", "claude/factory-2"],
            status.GetProperty("runs").EnumerateObject().Select(run => run.Name));
        JsonElement open = status.GetProperty("runs").GetProperty("claude/Alpha-4");
        Assert.Equal("claude", open.GetProperty("root").GetString());
        Assert.Equal("review", open.GetProperty("request").GetString());
        Assert.Equal(RunStatus.Stopped, open.GetProperty("result").GetString());
        Assert.Equal("2026-11-26T10:00:00.000Z", open.GetProperty("endedAt").GetString());
        JsonElement ended = status.GetProperty("runs").GetProperty("claude/factory-2");
        Assert.Equal("ok", ended.GetProperty("result").GetString());
        Assert.Equal("Kept reason", ended.GetProperty("reason").GetString());
        JsonElement tap = status.GetProperty("taps").GetProperty("claude/Alpha-4");
        Assert.Equal("claude", tap.GetProperty("root").GetString());
        Assert.Equal("merge", tap.GetProperty("action").GetString());
        Assert.Equal("claude", Assert.Single(status.GetProperty("prs").EnumerateArray()).GetProperty("root").GetString());
        Assert.Equal("claude",
            Assert.Single(status.GetProperty("skipped").EnumerateArray()).GetProperty("root").GetString());
        Assert.Equal("claude", status.GetProperty("pick").GetProperty("root").GetString());
        Assert.Empty(status.GetProperty("rootErrors").EnumerateObject());
        Assert.Empty(status.GetProperty("rootPolls").EnumerateObject());
    }

    // --- job 882: the last good poll per root ---------------------------------------------------

    /// <summary>AC-1, AC-7: <c>rootPolls</c> written for both kinds survives a restart and shows in
    /// <c>/api/status</c> next to an unchanged <c>lastPoll</c>.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task RootPolls_SurviveARestart_AndShowInTheRoute_NextToLastPoll()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-status-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (PrWatchFactory first = new(folder, ownsFolder: false))
            {
                using HttpClient client = await Start(first);
                DateTimeOffset now = first.Clock.GetUtcNow();
                first.Services.GetRequiredService<StatusStore>().Update(status => status with
                {
                    LastPoll = now,
                    RootPolls = status.RootPolls
                        .SetItem(RootKinds.Claude, now)
                        .SetItem(RootKinds.Game, now.AddMinutes(-7)),
                });
            }

            using PrWatchFactory second = new(folder, ownsFolder: false);
            using HttpClient again = await Start(second);
            using JsonDocument body = JsonDocument.Parse(await again.GetStringAsync(Route));

            Assert.Equal("2026-11-26T10:00:00.000Z", body.RootElement.GetProperty("lastPoll").GetString());
            JsonElement polls = body.RootElement.GetProperty("rootPolls");
            Assert.Equal(["claude", "game"], polls.EnumerateObject().Select(poll => poll.Name));
            Assert.Equal("2026-11-26T10:00:00.000Z", polls.GetProperty("claude").GetString());
            Assert.Equal("2026-11-26T09:53:00.000Z", polls.GetProperty("game").GetString());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>AC-10: a stored <c>rootPolls</c> with an unknown kind, a value that is no time or no object loads as
    /// empty, and the rest of the file still loads; a file without the field loads empty too.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("{\"other\":\"2026-11-26T09:00:00.000Z\"}")]
    [InlineData("{\"claude\":5}")]
    [InlineData("{\"claude\":\"yesterday\"}")]
    [InlineData("{\"claude\":null}")]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    [InlineData(null)]
    public void InvalidOrMissingRootPolls_LoadAsEmpty_AndKeepLastPollAndPrs(string? rootPolls)
    {
        using TempFolder folder = new();
        string head = new('a', 40);
        File.WriteAllText(Path.Combine(folder.Path, "status.json"),
            "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\","
            + (rootPolls is null ? "" : "\"rootPolls\":" + rootPolls + ",")
            + "\"prs\":[{\"project\":\"Alpha\",\"number\":4,"
            + "\"title\":\"T\",\"author\":\"a\",\"url\":null,\"headSha\":\"" + head + "\","
            + "\"headSeenAt\":\"2026-11-26T08:00:00.000Z\",\"trusted\":false,\"request\":null,"
            + "\"requestUnused\":false,\"round\":null}]}");

        Status loaded = new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current;

        Assert.Empty(loaded.RootPolls);
        Assert.Equal(FakeClock.DefaultNow.AddHours(-1), loaded.LastPoll);
        Assert.Equal("Alpha", Assert.Single(loaded.Prs).Project);
    }

    /// <summary>AC-10: a valid stored <c>rootPolls</c> loads as it was.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void ValidRootPolls_Load()
    {
        using TempFolder folder = new();
        File.WriteAllText(Path.Combine(folder.Path, "status.json"),
            "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\","
            + "\"rootPolls\":{\"game\":\"2026-11-26T08:00:00.000Z\",\"claude\":\"2026-11-26T09:00:00.000Z\"}}");

        Status loaded = new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current;

        Assert.Equal(["claude", "game"], loaded.RootPolls.Keys);
        Assert.Equal(FakeClock.DefaultNow.AddHours(-1), loaded.RootPolls[RootKinds.Claude]);
        Assert.Equal(FakeClock.DefaultNow.AddHours(-2), loaded.RootPolls[RootKinds.Game]);
    }

    // --- job 444: every non-fatal write error is caught ---------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [MemberData(nameof(LedgerTests.NonFatalTypes), MemberType = typeof(LedgerTests))]
    public void WriterThatThrows_UpdateReturnsTheChange_WithStatusWriteFailed(string type)
    {
        using TempFolder temp = new();
        FakeClock clock = new(FakeClock.DefaultNow);
        StatusStore store = new(temp.Path, clock)
        {
            Writer = (_, _) => throw LedgerTests.Make(type, "status-marker"),
        };
        clock.Advance(TimeSpan.FromMinutes(3));

        Status next = store.Update(status => status with { LastPoll = FakeClock.DefaultNow });

        Assert.Equal(FakeClock.DefaultNow, next.LastPoll);
        Assert.Equal(new StatusError(StatusError.StatusWriteFailed, clock.GetUtcNow()), next.LastError);
        Assert.Same(next, store.Current);
        Assert.False(File.Exists(store.Path));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void AfterTheWriterWorksAgain_TheNextUpdate_WritesTheLatestStatus()
    {
        using TempFolder temp = new();
        FakeClock clock = new(FakeClock.DefaultNow);
        StatusStore store = new(temp.Path, clock)
        {
            Writer = (_, _) => throw new InvalidOperationException("status-marker"),
        };
        store.Update(status => status with { LastPoll = FakeClock.DefaultNow });

        store.Writer = PrivateFileWriter.Write;
        Status latest = store.Update(status => status with
        {
            Runs = status.Runs.SetItem("claude/Alpha-1", new RunStatus { ExitCode = 0 }),
        });

        Status reloaded = new StatusStore(temp.Path, clock).Current;
        Assert.Equal(FakeClock.DefaultNow, reloaded.LastPoll);
        Assert.Equal(0, reloaded.Runs["claude/Alpha-1"].ExitCode);
        Assert.Equal(StatusError.StatusWriteFailed, reloaded.LastError?.Code);
        Assert.Equal(JsonSerializer.Serialize(latest, PrWatchJson.FileOptions),
            JsonSerializer.Serialize(reloaded, PrWatchJson.FileOptions));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task WriterThatThrows_StoresNeitherTheMessageNorTheType_InTheRouteOrTheFile()
    {
        const string Marker = "secret-marker-7f3a";
        using PrWatchFactory factory = new();
        using HttpClient client = await Start(factory);
        StatusStore store = factory.Services.GetRequiredService<StatusStore>();
        UsageLedger ledger = factory.Services.GetRequiredService<UsageLedger>();
        ledger.Writer = (_, _) => throw new NotSupportedException(Marker);
        ledger.Start(factory.Clock.GetUtcNow());
        store.Writer = (_, _) => throw new InvalidOperationException(Marker);
        store.Update(status => status with { LastPoll = factory.Clock.GetUtcNow() });

        string body = await client.GetStringAsync(Route);
        Assert.Contains("\"lastError\":{\"code\":\"status_write_failed\",\"at\":\"2026-11-26T10:00:00.000Z\"}",
            body, StringComparison.Ordinal);

        store.Writer = PrivateFileWriter.Write;
        store.Update(status => status);
        string file = File.ReadAllText(StatusFile(factory));
        foreach (string text in new[] { body, file })
        {
            Assert.DoesNotContain(Marker, text, StringComparison.Ordinal);
            Assert.DoesNotContain("Exception", text, StringComparison.Ordinal);
            Assert.DoesNotContain("InvalidOperation", text, StringComparison.Ordinal);
            Assert.DoesNotContain("NotSupported", text, StringComparison.Ordinal);
        }

        using JsonDocument parsed = JsonDocument.Parse(file);
        Assert.Equal(["code", "at"],
            parsed.RootElement.GetProperty("lastError").EnumerateObject().Select(property => property.Name));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(typeof(OutOfMemoryException), false)]
    [InlineData(typeof(InsufficientExecutionStackException), false)]
    [InlineData(typeof(AccessViolationException), false)]
    [InlineData(typeof(ThreadInterruptedException), false)]
    [InlineData(typeof(IOException), true)]
    [InlineData(typeof(UnauthorizedAccessException), true)]
    [InlineData(typeof(InvalidOperationException), true)]
    [InlineData(typeof(NotSupportedException), true)]
    [InlineData(typeof(ArgumentException), true)]
    public void IsNonFatal_IsFalseOnlyForTheFatalRuntimeTypes(Type type, bool expected)
    {
        Exception exception = (Exception)Activator.CreateInstance(type)!;

        Assert.Equal(expected, StoreWrites.IsNonFatal(exception));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void WriterThatThrowsOutOfMemory_LeavesUpdate_AndKeepsTheStatus()
    {
        using TempFolder temp = new();
        StatusStore store = new(temp.Path, new FakeClock(FakeClock.DefaultNow))
        {
            Writer = (_, _) => throw new OutOfMemoryException(),
        };
        Status before = store.Current;

        Assert.Throws<OutOfMemoryException>(() => store.Update(status => status with { LastPoll = FakeClock.DefaultNow }));
        Assert.Same(before, store.Current);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void ChangeThatThrows_LeavesUpdate_AndKeepsTheStatus()
    {
        using TempFolder temp = new();
        StatusStore store = new(temp.Path, new FakeClock(FakeClock.DefaultNow));
        Status before = store.Current;

        Assert.Throws<InvalidOperationException>(() => store.Update(_ => throw new InvalidOperationException("change")));
        Assert.Same(before, store.Current);
        Assert.Null(store.Current.LastError);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void BeforeSaveThatThrows_LeavesUpdate_AndKeepsTheStatus()
    {
        using TempFolder temp = new();
        StatusStore store = new(temp.Path, new FakeClock(FakeClock.DefaultNow))
        {
            BeforeSave = _ => throw new InvalidOperationException("before-save"),
        };
        Status before = store.Current;

        Assert.Throws<InvalidOperationException>(() => store.Update(status => status with { LastPoll = FakeClock.DefaultNow }));
        Assert.Same(before, store.Current);
        Assert.Null(store.Current.LastError);
    }

    // --- job 560: release PRs into main are accepted, and either signal makes a release -------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("Alpha", "develop", true)]
    [InlineData("Alpha", "main", true)]
    [InlineData("Alpha", "feature", false)]
    [InlineData("Alpha", "Main", false)]
    [InlineData("Alpha", "main ", false)]
    [InlineData("Alpha", "", false)]
    [InlineData("Alpha", null, false)]
    [InlineData("factory", "main", true)]
    [InlineData("factory", "develop", true)]
    [InlineData("factory", "feature", false)]
    [InlineData("factory", "Develop", false)]
    [InlineData("factory", "Main", false)]
    [InlineData("factory", "main ", false)]
    [InlineData("factory", "", false)]
    [InlineData("factory", null, false)]
    public void IsBase_ForTheClaudeKind_TakesExactlyDevelopOrMain_ForEveryProject(string project, string? branch,
        bool expected)
    {
        Assert.Equal(expected, PrRules.IsBase("claude", project, branch));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("main", false, true)]
    [InlineData("main", true, true)]
    [InlineData("develop", true, true)]
    [InlineData("feature", true, true)]
    [InlineData(null, true, true)]
    [InlineData("develop", false, false)]
    [InlineData("feature", false, false)]
    [InlineData("Main", false, false)]
    [InlineData(null, false, false)]
    public void IsRelease_IsBaseMainOrThePolledRelease(string? branch, bool polled, bool expected)
    {
        Assert.Equal(expected, PrRules.IsRelease(branch, polled));
    }

    // --- job 552: job, release, rework and reuse survive a restart, re-checked -------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void JobReleaseReworkAndReuse_SurviveARestart()
    {
        using TempFolder folder = new();
        string head = new('a', 40);
        StatusStore store = new(folder.Path, new FakeClock(FakeClock.DefaultNow));
        PrStatus pr = new()
        {
            Project = "Alpha",
            Number = 4,
            Title = "T",
            Author = "a",
            HeadSha = head,
            HeadSeenAt = FakeClock.DefaultNow,
            Trusted = true,
            Job = "123-demo-job",
            Release = true,
            Rework = new ReworkStatus { Job = "123-demo-job", Command = "/factory rework 123-demo-job --from-pr" },
            Round = new RoundStatus
            {
                K = 1,
                HeadSha = head,
                Current = true,
                Clean = false,
                Reuse = new ReuseStatus { Reused = false, Reasons = ["the base moved"] },
            },
        };
        store.Update(status => status with { Prs = [pr] });

        PrStatus loaded = Assert.Single(new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current.Prs);

        Assert.Equal("123-demo-job", loaded.Job);
        Assert.True(loaded.Release);
        Assert.Equal(pr.Rework, loaded.Rework);
        Assert.False(loaded.Round!.Reuse!.Reused);
        Assert.Equal(["the base moved"], loaded.Round.Reuse.Reasons);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("\"job\":\"../etc\",", null, null)]
    [InlineData("\"job\":\"123-Demo\",", null, null)]
    [InlineData("\"job\":5,", null, null)]
    [InlineData("\"job\":{\"x\":1},", null, null)]
    [InlineData("\"rework\":{\"job\":\"123-demo-job\",\"command\":\"rm -rf ~\"},", null, null)]
    [InlineData("\"rework\":{\"job\":\"../x\",\"command\":\"/factory rework ../x --from-pr\"},", null, null)]
    [InlineData("\"rework\":\"/factory rework 123-demo-job --from-pr\",", null, null)]
    [InlineData("\"release\":\"yes\",", null, null)]
    [InlineData("", "\"reuse\":{\"reused\":\"no\"}", null)]
    [InlineData("", "\"reuse\":{\"reused\":false,\"reasons\":\"x\"}", null)]
    [InlineData("", "\"reuse\":[1]", null)]
    [InlineData("", "\"reuse\":{\"reused\":true,\"reasons\":null}", true)]
    [InlineData("", "\"reuse\":{\"reused\":false,\"reasons\":[\"a\",2,\"b\",\"c\",\"d\",\"e\",\"f\"]}", false)]
    public void InvalidJobReworkOrReuse_LoadsAsNull_AndThePrStays(string prPart, string? roundPart, bool? reused)
    {
        using TempFolder folder = new();
        string head = new('a', 40);
        File.WriteAllText(Path.Combine(folder.Path, "status.json"),
            "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\",\"prs\":[{\"project\":\"Alpha\",\"number\":4,"
            + "\"title\":\"T\",\"author\":\"a\",\"url\":null,\"headSha\":\"" + head + "\","
            + "\"headSeenAt\":\"2026-11-26T08:00:00.000Z\",\"trusted\":false,\"request\":null," + prPart
            + "\"round\":{\"k\":1,\"headSha\":\"" + head + "\",\"current\":true,\"clean\":false"
            + (roundPart is null ? "" : "," + roundPart) + "}}]}");

        Status loaded = new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current;

        PrStatus pr = Assert.Single(loaded.Prs);
        Assert.Equal(4, pr.Number);
        Assert.Null(pr.Job);
        Assert.False(pr.Release);
        Assert.Null(pr.Rework);
        Assert.NotNull(pr.Round);
        Assert.Equal(reused, pr.Round.Reuse?.Reused);
        if (reused == false)
        {
            Assert.Equal(["a", "b", "c", "d", "e"], pr.Round.Reuse!.Reasons);
        }
    }

    // --- job 572: nits and nitsOnly survive a restart, checked again --------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void NitsAndNitsOnly_SurviveARestart()
    {
        using TempFolder folder = new();
        string head = new('a', 40);
        StatusStore store = new(folder.Path, new FakeClock(FakeClock.DefaultNow));
        PrStatus pr = new()
        {
            Project = "Alpha",
            Number = 4,
            Title = "T",
            Author = "a",
            HeadSha = head,
            HeadSeenAt = FakeClock.DefaultNow,
            Trusted = false,
            Round = new RoundStatus { K = 1, HeadSha = head, Current = true, Clean = false, NitsOnly = true, Nits = 7 },
        };
        store.Update(status => status with { Prs = [pr] });

        PrStatus loaded = Assert.Single(new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current.Prs);

        Assert.True(loaded.Round!.NitsOnly);
        Assert.Equal(7, loaded.Round.Nits);
    }

    // clean, stored round part → loaded NitsOnly, loaded Nits
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(false, "\"nits\":2,\"nitsOnly\":true", true, 2)]
    [InlineData(false, "", false, null)]
    [InlineData(false, "\"nits\":0,\"nitsOnly\":true", false, 0)]
    [InlineData(false, "\"nits\":21,\"nitsOnly\":true", false, null)]
    [InlineData(false, "\"nits\":-3,\"nitsOnly\":true", false, null)]
    [InlineData(false, "\"nits\":2.5,\"nitsOnly\":true", false, null)]
    [InlineData(false, "\"nits\":\"2\",\"nitsOnly\":true", false, null)]
    [InlineData(false, "\"nits\":{},\"nitsOnly\":true", false, null)]
    [InlineData(false, "\"nits\":2,\"nitsOnly\":\"true\"", false, 2)]
    [InlineData(false, "\"nits\":2,\"nitsOnly\":1", false, 2)]
    [InlineData(false, "\"nits\":2,\"nitsOnly\":[true]", false, 2)]
    [InlineData(true, "\"nits\":2,\"nitsOnly\":true", false, 2)]
    public void TamperedNitsOrNitsOnly_LoadAsNotNitOnly_AndThePrStays(bool clean, string roundPart, bool nitsOnly,
        int? nits)
    {
        using TempFolder folder = new();
        string head = new('a', 40);
        File.WriteAllText(Path.Combine(folder.Path, "status.json"),
            "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\",\"prs\":[{\"project\":\"Alpha\",\"number\":4,"
            + "\"title\":\"T\",\"author\":\"a\",\"url\":null,\"headSha\":\"" + head + "\","
            + "\"headSeenAt\":\"2026-11-26T08:00:00.000Z\",\"trusted\":false,\"request\":null,"
            + "\"round\":{\"k\":1,\"headSha\":\"" + head + "\",\"current\":true,\"clean\":" + (clean ? "true" : "false")
            + (roundPart.Length == 0 ? "" : "," + roundPart) + "}}]}");

        Status loaded = new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current;

        PrStatus pr = Assert.Single(loaded.Prs);
        Assert.Equal(4, pr.Number);
        Assert.NotNull(pr.Round);
        Assert.Equal(clean, pr.Round.Clean);
        Assert.Equal(nitsOnly, pr.Round.NitsOnly);
        Assert.Equal(nits, pr.Round.Nits);
    }

    // --- job 576: lowNitsOnly survives a restart, checked again -------------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void LowNitsOnly_SurvivesARestart()
    {
        using TempFolder folder = new();
        string head = new('a', 40);
        StatusStore store = new(folder.Path, new FakeClock(FakeClock.DefaultNow));
        PrStatus pr = new()
        {
            Project = "Alpha",
            Number = 4,
            Title = "T",
            Author = "a",
            HeadSha = head,
            HeadSeenAt = FakeClock.DefaultNow,
            Trusted = true,
            Round = new RoundStatus
            {
                K = 1, HeadSha = head, Current = true, Clean = false, NitsOnly = true, Nits = 2, LowNitsOnly = true,
            },
        };
        store.Update(status => status with { Prs = [pr] });

        PrStatus loaded = Assert.Single(new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current.Prs);

        Assert.True(loaded.Round!.LowNitsOnly);
        Assert.True(PrRules.IsLowNitsOnly(loaded.Round));
    }

    // clean, stored round part → loaded LowNitsOnly
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(false, "\"nits\":2,\"nitsOnly\":true,\"lowNitsOnly\":true", true)]
    [InlineData(false, "\"nits\":2,\"nitsOnly\":true", false)]
    [InlineData(false, "\"nits\":2,\"nitsOnly\":true,\"lowNitsOnly\":\"true\"", false)]
    [InlineData(false, "\"nits\":2,\"nitsOnly\":true,\"lowNitsOnly\":1", false)]
    [InlineData(false, "\"nits\":2,\"nitsOnly\":true,\"lowNitsOnly\":null", false)]
    [InlineData(false, "\"nits\":2,\"nitsOnly\":true,\"lowNitsOnly\":{}", false)]
    [InlineData(false, "\"nits\":2,\"nitsOnly\":false,\"lowNitsOnly\":true", false)]
    [InlineData(false, "\"nits\":0,\"nitsOnly\":true,\"lowNitsOnly\":true", false)]
    [InlineData(false, "\"nits\":21,\"nitsOnly\":true,\"lowNitsOnly\":true", false)]
    [InlineData(false, "\"lowNitsOnly\":true", false)]
    [InlineData(true, "\"nits\":2,\"nitsOnly\":true,\"lowNitsOnly\":true", false)]
    public void TamperedLowNitsOnly_LoadsAsFalse_AndThePrStays(bool clean, string roundPart, bool expected)
    {
        using TempFolder folder = new();
        string head = new('a', 40);
        File.WriteAllText(Path.Combine(folder.Path, "status.json"),
            "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\",\"prs\":[{\"project\":\"Alpha\",\"number\":4,"
            + "\"title\":\"T\",\"author\":\"a\",\"url\":null,\"headSha\":\"" + head + "\","
            + "\"headSeenAt\":\"2026-11-26T08:00:00.000Z\",\"trusted\":true,\"request\":null,"
            + "\"round\":{\"k\":1,\"headSha\":\"" + head + "\",\"current\":true,\"clean\":" + (clean ? "true" : "false")
            + "," + roundPart + "}}]}");

        Status loaded = new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current;

        PrStatus pr = Assert.Single(loaded.Prs);
        Assert.Equal(4, pr.Number);
        Assert.NotNull(pr.Round);
        Assert.Equal(expected, pr.Round.LowNitsOnly);
        Assert.Equal(expected, PrRules.IsLowNitsOnly(pr.Round));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void StoredReuseReasons_AreSanitizedAgainOnLoad()
    {
        using TempFolder folder = new();
        string head = new('a', 40);
        string reason = "token=" + new string('s', 40) + " " + new string('x', 600);
        JsonObject file = new()
        {
            ["prs"] = new JsonArray(new JsonObject
            {
                ["project"] = "Alpha",
                ["number"] = 4,
                ["title"] = "T",
                ["author"] = "a",
                ["headSha"] = head,
                ["headSeenAt"] = "2026-11-26T08:00:00.000Z",
                ["trusted"] = true,
                ["round"] = new JsonObject
                {
                    ["k"] = 1,
                    ["headSha"] = head,
                    ["current"] = true,
                    ["clean"] = false,
                    ["reuse"] = new JsonObject { ["reused"] = false, ["reasons"] = new JsonArray(reason) },
                },
            }),
        };
        File.WriteAllText(Path.Combine(folder.Path, "status.json"), file.ToJsonString());

        PrStatus pr = Assert.Single(new StatusStore(folder.Path, new FakeClock(FakeClock.DefaultNow)).Current.Prs);

        string kept = Assert.Single(pr.Round!.Reuse!.Reasons);
        Assert.Equal(RunReason.Sanitize(reason), kept);
        Assert.True(kept.Length <= RunReason.MaxLength);
        Assert.DoesNotContain(new string('s', 40), kept, StringComparison.Ordinal);
    }

    private static async Task<HttpClient> Start(PrWatchFactory factory)
    {
        using (HttpClient anonymous = factory.CreateClient())
        {
            using HttpResponseMessage health = await anonymous.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        return factory.CreateTokenClient();
    }

    private static string StatusFile(PrWatchFactory factory)
    {
        return Path.Combine(factory.DataFolder, "status.json");
    }

    /// <summary>A temp folder of its own, deleted on dispose.</summary>
    private sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "prwatch-status-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
