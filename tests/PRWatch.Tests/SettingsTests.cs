using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace PRWatch.Tests;

/// <summary><c>GET</c>/<c>POST /api/settings</c> and <c>prwatch-settings.json</c>: defaults, merge and save,
/// validation, the token gate, unreadable files, symlinks and RoomKit's own <c>settings.json</c>. Each test has its
/// own host, temp folder and temp factory root.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class SettingsTests
{
    private const string Route = "/api/settings";

    // RoomKit's update route: GET shows the stored autoUpdate (its settings route takes only POST, never used here).
    private const string UpdateRoute = "/api/update";

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_WithoutFile_ReturnsTheDefaults_AndWritesNothing()
    {
        using PrWatchFactory factory = NewHost(out string root, out _);
        using HttpClient client = await Start(factory);

        using HttpResponseMessage response = await client.GetAsync(Route);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonNode expected = Defaults(root);
        AssertJson(expected, await response.Content.ReadAsStringAsync());
        Assert.False(File.Exists(SettingsFile(factory)));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_WithoutFactoryRoot_HasNullRoot_AndEmptyDerivedValues()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = await Start(factory);

        string body = await client.GetStringAsync(Route);

        JsonObject expected = Defaults(null);
        AssertJson(expected, body);
        Assert.False(File.Exists(SettingsFile(factory)));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_WithAnInvalidConfiguredRoot_HasEmptyDerivedValues()
    {
        using PrWatchFactory factory = new();
        string empty = Directory.CreateDirectory(Path.Combine(factory.TempFolder, "empty")).FullName;
        factory.FactoryRoot = empty;
        using HttpClient client = await Start(factory);

        using JsonDocument body = JsonDocument.Parse(await client.GetStringAsync(Route));

        JsonElement claude = body.RootElement.GetProperty("roots").GetProperty("claude");
        Assert.Equal(empty, claude.GetProperty("path").GetString());
        Assert.Equal(JsonValueKind.Null, claude.GetProperty("effectiveMode").ValueKind);
        Assert.Equal(JsonValueKind.Null, claude.GetProperty("effectiveModel").ValueKind);
        Assert.Equal(0, claude.GetProperty("knownProjects").GetArrayLength());
        Assert.Equal(0, claude.GetProperty("knownModes").GetArrayLength());
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Post_MergesSavesAndKeeps_AcrossAFreshHost()
    {
        using PrWatchFactory factory = NewHost(out string root, out _);
        JsonObject expected = Defaults(root);
        expected["pollMinutes"] = 7;
        expected["roots"]!["claude"]!["projects"] = new JsonArray("Alpha");
        using (HttpClient client = await Start(factory))
        {
            using HttpResponseMessage posted = await Post(client,
                "{\"pollMinutes\":7,\"roots\":{\"claude\":{\"projects\":[\"Alpha\"]}}}");
            Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
            AssertJson(expected, await posted.Content.ReadAsStringAsync());
            AssertJson(expected, await client.GetStringAsync(Route));
        }

        Assert.True(File.Exists(SettingsFile(factory)));
        using PrWatchFactory second = new(factory.TempFolder, ownsFolder: false) { FactoryRoot = root };
        using HttpClient again = await Start(second);
        AssertJson(expected, await again.GetStringAsync(Route));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Post_EveryField_IsSaved_AndModeAndModelFollowTheMode()
    {
        using PrWatchFactory factory = NewHost(out string root, out string claude);
        // The paths come from the file: no page may name one.
        File.WriteAllText(Path.Combine(factory.CreateDataFolder(), "prwatch-settings.json"), Fill(
            "{\"claudePath\":\"{claude}\",\"roots\":{\"claude\":{\"path\":\"{root}\"},\"game\":{\"path\":\"{game}\"}}}",
            factory.TempFolder, root, claude));
        using HttpClient client = await Start(factory);
        string body = Fill("""
            {"enabled":true,"roots":{
               "claude":{"projects":["Beta","factory"],"reviewerMode":"cheap",
                         "autoReviewTrusted":false,"autoMergeTrusted":true},
               "game":{"projects":["Gamma"],"reviewerMode":null,
                       "autoReviewTrusted":true,"autoMergeTrusted":false}},
             "pollMinutes":60,"quietMinutes":0,
             "maxBudgetUsd":0.1,"brakeFiveHourPercent":1,"brakeSevenDayPercent":100,"brakeFiveHourUsd":500,
             "brakeSevenDayUsd":0.5,"brakeRunsPerHour":10}
            """, factory.TempFolder, root, claude);

        using HttpResponseMessage response = await Post(client, body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonObject expected = (JsonObject)JsonNode.Parse(body)!;
        expected["claudePath"] = claude;
        JsonObject claudeRoot = (JsonObject)expected["roots"]!["claude"]!;
        claudeRoot.Insert(0, "path", root);
        claudeRoot["effectiveMode"] = "cheap";
        claudeRoot["effectiveModel"] = "haiku";
        claudeRoot["knownProjects"] = new JsonArray("Alpha", "Beta", "factory");
        claudeRoot["knownModes"] = new JsonArray("cheap", "quality");
        JsonObject gameRoot = (JsonObject)expected["roots"]!["game"]!;
        gameRoot.Insert(0, "path", Path.Combine(factory.TempFolder, "game-root"));
        gameRoot["effectiveMode"] = "quality";
        gameRoot["effectiveModel"] = "sonnet";
        gameRoot["knownProjects"] = new JsonArray("Alpha", "factory", "Gamma", "Kessa");
        gameRoot["knownModes"] = new JsonArray("cheap", "quality");
        AssertJson(expected, await response.Content.ReadAsStringAsync());
        AssertJson(expected, await client.GetStringAsync(Route));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Post_FactoryAlone_IsSaved_AndFactoryStaysAKnownProject()
    {
        using PrWatchFactory factory = NewHost(out _, out _);
        using HttpClient client = await Start(factory);

        using HttpResponseMessage response = await Post(client, "{\"roots\":{\"claude\":{\"projects\":[\"factory\"]}}}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument saved = JsonDocument.Parse(await client.GetStringAsync(Route));
        JsonElement claude = saved.RootElement.GetProperty("roots").GetProperty("claude");
        Assert.Equal(["factory"], claude.GetProperty("projects").EnumerateArray().Select(item => item.GetString()));
        Assert.Contains("factory", claude.GetProperty("knownProjects").EnumerateArray().Select(item => item.GetString()));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Post_NullsResetToAllProjectsAndTheDefaultMode()
    {
        using PrWatchFactory factory = NewHost(out string root, out _);
        using HttpClient client = await Start(factory);
        using HttpResponseMessage first = await Post(client,
            "{\"roots\":{\"claude\":{\"projects\":[\"Alpha\"],\"reviewerMode\":\"cheap\"}}}");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using HttpResponseMessage second = await Post(client,
            "{\"roots\":{\"claude\":{\"projects\":null,\"reviewerMode\":null}}}");

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        AssertJson(Defaults(root), await second.Content.ReadAsStringAsync());
    }

    public static TheoryData<string, string[]> InvalidBodies => new()
    {
        { "{\"pollMinutes\":0}", ["pollMinutes"] },
        { "{\"pollMinutes\":61}", ["pollMinutes"] },
        { "{\"pollMinutes\":7.5}", ["pollMinutes"] },
        { "{\"pollMinutes\":\"x\"}", ["pollMinutes"] },
        { "{\"pollMinutes\":null}", ["pollMinutes"] },
        { "{\"quietMinutes\":-1}", ["quietMinutes"] },
        { "{\"quietMinutes\":121}", ["quietMinutes"] },
        { "{\"maxBudgetUsd\":0.09}", ["maxBudgetUsd"] },
        { "{\"maxBudgetUsd\":20.01}", ["maxBudgetUsd"] },
        { "{\"maxBudgetUsd\":\"2\"}", ["maxBudgetUsd"] },
        { "{\"brakeFiveHourPercent\":0}", ["brakeFiveHourPercent"] },
        { "{\"brakeFiveHourPercent\":101}", ["brakeFiveHourPercent"] },
        { "{\"brakeSevenDayPercent\":0}", ["brakeSevenDayPercent"] },
        { "{\"brakeSevenDayPercent\":101}", ["brakeSevenDayPercent"] },
        { "{\"brakeFiveHourUsd\":0.4}", ["brakeFiveHourUsd"] },
        { "{\"brakeFiveHourUsd\":500.5}", ["brakeFiveHourUsd"] },
        { "{\"brakeSevenDayUsd\":0.4}", ["brakeSevenDayUsd"] },
        { "{\"brakeSevenDayUsd\":501}", ["brakeSevenDayUsd"] },
        { "{\"brakeRunsPerHour\":0}", ["brakeRunsPerHour"] },
        { "{\"brakeRunsPerHour\":61}", ["brakeRunsPerHour"] },
        { "{\"enabled\":\"yes\"}", ["enabled"] },
        { "{\"roots\":{\"claude\":{\"autoReviewTrusted\":1}}}", ["roots.claude.autoReviewTrusted"] },
        { "{\"roots\":{\"claude\":{\"autoMergeTrusted\":null}}}", ["roots.claude.autoMergeTrusted"] },
        { "{\"secretKey123\":1}", ["_unknown"] },
        { "{\"pollMinutes\":7,\"pollMinutes\":8}", ["pollMinutes"] },
        { "{\"factoryRoot\":\"{root}\"}", ["_unknown"] },
        { "{\"projects\":[\"Alpha\"]}", ["_unknown"] },
        { "{\"autoMergeTrusted\":true}", ["_unknown"] },
        { "{\"roots\":{\"claude\":{\"command\":\"/game pr\"}}}", ["roots"] },
        { "{\"roots\":{\"game\":{\"--allowedTools\":\"Bash\"}}}", ["roots"] },
        { "{\"roots\":{\"claude\":5}}", ["roots"] },
        { "{\"roots\":[]}", ["roots"] },
        { "{\"roots\":null}", ["roots"] },
        { "{\"roots\":{\"claude\":{\"projects\":[\"Gamma\"]}}}", ["roots.claude.projects"] },
        { "{\"roots\":{\"claude\":{\"projects\":[\"alpha\"]}}}", ["roots.claude.projects"] },
        { "{\"roots\":{\"claude\":{\"projects\":[\"NotAProject\"]}}}", ["roots.claude.projects"] },
        { "{\"roots\":{\"claude\":{\"projects\":[]}}}", ["roots.claude.projects"] },
        { "{\"roots\":{\"claude\":{\"projects\":[\"Alpha\",\"Alpha\"]}}}", ["roots.claude.projects"] },
        { "{\"roots\":{\"claude\":{\"projects\":\"Alpha\"}}}", ["roots.claude.projects"] },
        { "{\"roots\":{\"claude\":{\"projects\":[1]}}}", ["roots.claude.projects"] },
        { "{\"roots\":{\"game\":{\"projects\":[\"Gamma\"]}}}", ["roots.game.projects"] },
        { "{\"roots\":{\"claude\":{\"reviewerMode\":\"turbo\"}}}", ["roots.claude.reviewerMode"] },
        { "{\"roots\":{\"claude\":{\"reviewerMode\":[\"cheap\"]}}}", ["roots.claude.reviewerMode"] },
        { "{\"enabled\":true}", ["enabled"] },
        { "{\"quietMinutes\":999,\"brakeRunsPerHour\":0,\"pollMinutes\":0}",
            ["brakeRunsPerHour", "pollMinutes", "quietMinutes"] },
        { "{\"pollMinutes\":0,\"evil\":1}", ["_unknown", "pollMinutes"] },
        { "[]", [] },
        { "\"text\"", [] },
        { "42", [] },
        { "null", [] },
        { "{not json", [] },
        { "", [] },
    };

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [MemberData(nameof(InvalidBodies))]
    public async Task Post_Invalid_Is400WithTheFieldNames_AndLeavesTheFile(string template, string[] fields)
    {
        using PrWatchFactory factory = NewHost(out string root, out string claude);
        Directory.CreateDirectory(Path.Combine(factory.TempFolder, "empty"));
        File.CreateSymbolicLink(Path.Combine(factory.TempFolder, "link"), root);
        File.WriteAllText(Path.Combine(factory.TempFolder, "plain.txt"), "not a program\n");
        using HttpClient client = await Start(factory);
        string body = Fill(template, factory.TempFolder, root, claude);
        string expected = "{\"error\":\"invalid_settings\",\"fields\":["
            + string.Join(",", fields.Select(field => "\"" + field + "\"")) + "]}";

        using HttpResponseMessage absent = await Post(client, body);
        Assert.Equal(HttpStatusCode.BadRequest, absent.StatusCode);
        Assert.Equal(expected, await absent.Content.ReadAsStringAsync());
        Assert.False(File.Exists(SettingsFile(factory)));

        using HttpResponseMessage valid = await Post(client, "{\"pollMinutes\":9}");
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        byte[] before = File.ReadAllBytes(SettingsFile(factory));

        using HttpResponseMessage present = await Post(client, body);
        Assert.Equal(HttpStatusCode.BadRequest, present.StatusCode);
        Assert.Equal(expected, await present.Content.ReadAsStringAsync());
        Assert.Equal(before, File.ReadAllBytes(SettingsFile(factory)));
        using JsonDocument now = JsonDocument.Parse(await client.GetStringAsync(Route));
        Assert.Equal(9, now.RootElement.GetProperty("pollMinutes").GetInt32());
    }

    /// <summary>Job 1083, AC-1: over HTTP a path is refused with a code of its own.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("{\"claudePath\":\"{claude}\"}")]
    [InlineData("{\"pollMinutes\":9,\"roots\":{\"game\":{\"path\":\"{game}\"}}}")]
    public async Task Post_WithAPath_Is409_AndSavesNothing(string template)
    {
        using PrWatchFactory factory = NewHost(out string root, out string claude);
        using HttpClient client = await Start(factory);

        using HttpResponseMessage response = await Post(client, Fill(template, factory.TempFolder, root, claude));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("{\"error\":\"paths_only_on_machine\"}", await response.Content.ReadAsStringAsync());
        Assert.False(File.Exists(SettingsFile(factory)));
        AssertJson(Defaults(root), await client.GetStringAsync(Route));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Post_LargerThan16KB_Is400WithNoFields()
    {
        using PrWatchFactory factory = NewHost(out _, out _);
        using HttpClient client = await Start(factory);
        string body = "{\"pollMinutes\":7" + new string(' ', 16 * 1024) + "}";

        using HttpResponseMessage response = await Post(client, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("{\"error\":\"invalid_settings\",\"fields\":[]}", await response.Content.ReadAsStringAsync());
        Assert.False(File.Exists(SettingsFile(factory)));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Post_Exactly16KB_IsRead()
    {
        using PrWatchFactory factory = NewHost(out _, out _);
        using HttpClient client = await Start(factory);
        string start = "{\"pollMinutes\":7";
        string body = start + new string(' ', (16 * 1024) - start.Length - 1) + "}";

        using HttpResponseMessage response = await Post(client, body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Routes_WithoutToken_Are401_AndPutIs405()
    {
        using PrWatchFactory factory = NewHost(out _, out _);
        using HttpClient client = await Start(factory);
        using HttpClient anonymous = factory.CreateClient();

        using HttpResponseMessage get = await anonymous.GetAsync(Route);
        using HttpResponseMessage post = await Post(anonymous, "{\"pollMinutes\":7}");
        using HttpResponseMessage status = await anonymous.GetAsync("/api/status");
        using HttpResponseMessage put = await client.PutAsync(
            Route, new StringContent("{\"pollMinutes\":7}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Unauthorized, get.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, status.StatusCode);
        Assert.Equal(RoomKitApp.UnauthorizedBody, await post.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.MethodNotAllowed, put.StatusCode);
        Assert.False(File.Exists(SettingsFile(factory)));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("{not json")]
    [InlineData("{\"pollMinutes\":\"x\",\"enabled\":true}")]
    [InlineData("{\"pollMinutes\":999,\"enabled\":true}")]
    [InlineData("{\"enabled\":true,\"surprise\":1}")]
    [InlineData("{\"roots\":{},\"factoryRoot\":null}")]
    [InlineData("{\"roots\":{\"claude\":{\"path\":null}},\"autoMergeTrusted\":true}")]
    public async Task UnreadableFile_GivesDefaults_ReportsIt_AndIsKeptUntilAValidPost(string content)
    {
        using PrWatchFactory factory = NewHost(out string root, out _);
        string file = Path.Combine(factory.CreateDataFolder(), "prwatch-settings.json");
        File.WriteAllText(file, content);
        byte[] before = File.ReadAllBytes(file);
        using HttpClient client = await Start(factory);

        AssertJson(Defaults(root), await client.GetStringAsync(Route));
        using JsonDocument status = JsonDocument.Parse(await client.GetStringAsync("/api/status"));
        JsonElement error = status.RootElement.GetProperty("lastError");
        Assert.Equal("settings_unreadable", error.GetProperty("code").GetString());
        Assert.Equal("2026-11-26T10:00:00.000Z", error.GetProperty("at").GetString());
        Assert.Equal(before, File.ReadAllBytes(file));

        using HttpResponseMessage posted = await Post(client, "{\"pollMinutes\":8}");
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        using JsonDocument saved = JsonDocument.Parse(File.ReadAllBytes(file));
        Assert.Equal(8, saved.RootElement.GetProperty("pollMinutes").GetInt32());
        Assert.False(saved.RootElement.GetProperty("enabled").GetBoolean());
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task ValidFile_IsLoadedAtStart_WithoutAnError()
    {
        using PrWatchFactory factory = NewHost(out _, out _);
        string file = Path.Combine(factory.CreateDataFolder(), "prwatch-settings.json");
        File.WriteAllText(file, "{\"quietMinutes\":3}");
        using HttpClient client = await Start(factory);

        using JsonDocument settings = JsonDocument.Parse(await client.GetStringAsync(Route));
        using JsonDocument status = JsonDocument.Parse(await client.GetStringAsync("/api/status"));

        Assert.Equal(3, settings.RootElement.GetProperty("quietMinutes").GetInt32());
        Assert.Equal(5, settings.RootElement.GetProperty("pollMinutes").GetInt32());
        Assert.Equal(JsonValueKind.Null, status.RootElement.GetProperty("lastError").ValueKind);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task SymlinkedSettingsFile_IsNotWrittenThrough_AndPostIs500()
    {
        using PrWatchFactory factory = NewHost(out string root, out _);
        string outside = Path.Combine(factory.TempFolder, "outside.json");
        File.WriteAllText(outside, "{\"pollMinutes\":6}");
        byte[] before = File.ReadAllBytes(outside);
        string file = Path.Combine(factory.CreateDataFolder(), "prwatch-settings.json");
        File.CreateSymbolicLink(file, outside);
        using HttpClient client = await Start(factory);

        AssertJson(Defaults(root), await client.GetStringAsync(Route));
        using HttpResponseMessage posted = await Post(client, "{\"pollMinutes\":8}");

        Assert.Equal(HttpStatusCode.InternalServerError, posted.StatusCode);
        Assert.Equal("{\"error\":\"save_failed\"}", await posted.Content.ReadAsStringAsync());
        Assert.Equal(before, File.ReadAllBytes(outside));
        Assert.NotNull(new FileInfo(file).LinkTarget);
        using JsonDocument now = JsonDocument.Parse(await client.GetStringAsync(Route));
        Assert.Equal(5, now.RootElement.GetProperty("pollMinutes").GetInt32());
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task RoomKitSettings_TokenAndFactoryRoot_StayUntouched()
    {
        using PrWatchFactory factory = NewHost(out string root, out string claude);
        string roomKit = Path.Combine(factory.CreateDataFolder(), "settings.json");
        File.WriteAllText(roomKit, "{\"autoUpdate\":true}");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(roomKit, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        byte[] roomKitBefore = File.ReadAllBytes(roomKit);
        string rootBefore = TestFactoryRoot.Hash(root);
        File.WriteAllText(SettingsFile(factory), Fill(
            "{\"claudePath\":\"{claude}\",\"roots\":{\"claude\":{\"path\":\"{root}\"}}}", factory.TempFolder, root, claude));
        using HttpClient client = await Start(factory);
        string token = factory.ReadToken();

        List<string> bodies = [await client.GetStringAsync(Route)];
        using (HttpResponseMessage posted = await Post(
            client, "{\"enabled\":true}"))
        {
            Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
            bodies.Add(await posted.Content.ReadAsStringAsync());
        }

        using (HttpResponseMessage invalid = await Post(client, "{\"pollMinutes\":0}"))
        {
            bodies.Add(await invalid.Content.ReadAsStringAsync());
        }

        factory.Services.GetRequiredService<StatusStore>()
            .Update(status => status with { LastPoll = factory.Clock.GetUtcNow() });
        bodies.Add(await client.GetStringAsync("/api/status"));
        bodies.Add(await client.GetStringAsync(Route));

        Assert.Equal(roomKitBefore, File.ReadAllBytes(roomKit));
        using JsonDocument update = JsonDocument.Parse(await client.GetStringAsync(UpdateRoute));
        Assert.True(update.RootElement.GetProperty("autoUpdate").GetBoolean());
        bodies.Add(File.ReadAllText(SettingsFile(factory)));
        bodies.Add(File.ReadAllText(Path.Combine(factory.DataFolder, "status.json")));
        foreach (string body in bodies)
        {
            Assert.DoesNotContain(token, body, StringComparison.Ordinal);
        }

        Assert.Equal(rootBefore, TestFactoryRoot.Hash(root));
        Assert.Equal(
            ["access-token", "prwatch-settings.json", "settings.json", "status.json"],
            Directory.EnumerateFiles(factory.DataFolder).Select(Path.GetFileName)
                .Where(name => name is "access-token" or "prwatch-settings.json" or "settings.json" or "status.json")
                .Order(StringComparer.Ordinal));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task SettingsAndStatusFiles_AreCreatedAs0600()
    {
        using PrWatchFactory factory = NewHost(out _, out _);
        using HttpClient client = await Start(factory);

        using HttpResponseMessage posted = await Post(client, "{\"pollMinutes\":8}");
        factory.Services.GetRequiredService<StatusStore>()
            .Update(status => status with { LastPoll = factory.Clock.GetUtcNow() });

        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(privateMode, File.GetUnixFileMode(SettingsFile(factory)));
        Assert.Equal(privateMode, File.GetUnixFileMode(Path.Combine(factory.DataFolder, "status.json")));
        Assert.Empty(Directory.EnumerateFiles(factory.DataFolder, "*.tmp"));
    }

    // --- job 573: one root per kind --------------------------------------------------------------------------

    /// <summary>AC-1: a file of the old one-root shape loads as <c>roots.claude</c> with exactly its five values and
    /// every shared field, and is saved back in the new shape as <c>0600</c>.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task OldShapeFile_LoadsAsTheClaudeRoot_AndIsSavedBackInTheNewShape()
    {
        using PrWatchFactory factory = NewHost(out string root, out string claude);
        string file = Path.Combine(factory.CreateDataFolder(), "prwatch-settings.json");
        File.WriteAllText(file, Fill("""
            {"enabled":true,"factoryRoot":"{root}","projects":["Beta"],"pollMinutes":9,"quietMinutes":4,
             "autoReviewTrusted":false,"autoMergeTrusted":true,"reviewerMode":"cheap","maxBudgetUsd":1.5,
             "brakeFiveHourPercent":50,"brakeSevenDayPercent":70,"brakeFiveHourUsd":4,"brakeSevenDayUsd":20,
             "brakeRunsPerHour":2,"claudePath":"{claude}"}
            """, factory.TempFolder, root, claude));
        if (!OperatingSystem.IsWindows())
        {
            // An older PRWatch wrote the file as 0600; the save keeps an existing file's mode.
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        using HttpClient client = await Start(factory);

        JsonObject expected = Defaults(root);
        expected["enabled"] = true;
        expected["pollMinutes"] = 9;
        expected["quietMinutes"] = 4;
        expected["maxBudgetUsd"] = 1.5;
        expected["brakeFiveHourPercent"] = 50;
        expected["brakeSevenDayPercent"] = 70;
        expected["brakeFiveHourUsd"] = 4;
        expected["brakeSevenDayUsd"] = 20;
        expected["brakeRunsPerHour"] = 2;
        expected["claudePath"] = claude;
        JsonObject claudeRoot = (JsonObject)expected["roots"]!["claude"]!;
        claudeRoot["projects"] = new JsonArray("Beta");
        claudeRoot["reviewerMode"] = "cheap";
        claudeRoot["autoReviewTrusted"] = false;
        claudeRoot["autoMergeTrusted"] = true;
        claudeRoot["effectiveMode"] = "cheap";
        claudeRoot["effectiveModel"] = "haiku";
        AssertJson(expected, await client.GetStringAsync(Route));

        using JsonDocument saved = JsonDocument.Parse(File.ReadAllBytes(file));
        Assert.False(saved.RootElement.TryGetProperty("factoryRoot", out _));
        Assert.False(saved.RootElement.TryGetProperty("autoMergeTrusted", out _));
        JsonElement stored = saved.RootElement.GetProperty("roots").GetProperty("claude");
        Assert.Equal(root, stored.GetProperty("path").GetString());
        Assert.True(stored.GetProperty("autoMergeTrusted").GetBoolean());
        Assert.Equal(9, saved.RootElement.GetProperty("pollMinutes").GetInt32());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }

        // The file loaded as valid settings, so it raised no settings error. (enabled is on, so a poll or run of the
        // test root may record its own error at any moment; that is not part of this test.)
        using JsonDocument status = JsonDocument.Parse(await client.GetStringAsync("/api/status"));
        JsonElement lastError = status.RootElement.GetProperty("lastError");
        Assert.True(lastError.ValueKind == JsonValueKind.Null
            || lastError.GetProperty("code").GetString() != StatusError.SettingsUnreadable, lastError.GetRawText());
    }

    /// <summary>AC-1: when the migrated file cannot be saved, the migrated settings are used and the old file is
    /// left as it was.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void OldShapeFile_WhenTheSaveFails_IsUsedInMemory_AndLeftAsItWas()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-migrate-" + Guid.NewGuid().ToString("N"));
        string data = Directory.CreateDirectory(Path.Combine(folder, "data")).FullName;
        try
        {
            string root = TestFactoryRoot.Create(folder);
            string file = Path.Combine(data, "prwatch-settings.json");
            File.WriteAllText(file, Fill("{\"factoryRoot\":\"{root}\",\"autoMergeTrusted\":true,\"pollMinutes\":7}",
                folder, root, "unused"));
            byte[] before = File.ReadAllBytes(file);
            File.SetUnixFileMode(data, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            FakeClock clock = new(FakeClock.DefaultNow);
            using SettingsStore store = new(data, null, new StatusStore(Path.Combine(folder, "status"), clock), clock);

            Assert.Equal(root, store.Current.Roots.Claude.Path);
            Assert.True(store.Current.Roots.Claude.AutoMergeTrusted);
            Assert.Equal(7, store.Current.PollMinutes);
            Assert.Null(store.Current.Roots.Game.Path);
            Assert.Equal(before, File.ReadAllBytes(file));
            Assert.Equal([file], Directory.EnumerateFiles(data));
        }
        finally
        {
            File.SetUnixFileMode(data, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>AC-3: a newly added game root starts with auto-merge off (on only in a later request), and a change
    /// of one root never changes the other.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task AddedGameRoot_HasAutoMergeOff_UntilALaterRequest_AndLeavesTheClaudeRoot()
    {
        using PrWatchFactory factory = NewHost(out string root, out string claude);
        using HttpClient client = await Start(factory);
        using (HttpResponseMessage on = await Post(client,
            "{\"roots\":{\"claude\":{\"autoMergeTrusted\":true,\"projects\":[\"Alpha\"]}}}"))
        {
            Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        }

        JsonNode claudeBefore = JsonNode.Parse(await client.GetStringAsync(Route))!["roots"]!["claude"]!.DeepClone();

        // No page may name a path, so the root is added in the store itself.
        using (JsonDocument added = JsonDocument.Parse(Fill(
            "{\"roots\":{\"game\":{\"path\":\"{game}\",\"projects\":[\"Gamma\"]}}}", factory.TempFolder, root, claude)))
        {
            Assert.NotNull(factory.Services.GetRequiredService<SettingsStore>().Change(added.RootElement).Saved);
        }

        JsonNode view = JsonNode.Parse(await client.GetStringAsync(Route))!;
        Assert.False(view["roots"]!["game"]!["autoMergeTrusted"]!.GetValue<bool>());
        Assert.True(JsonNode.DeepEquals(claudeBefore, view["roots"]!["claude"]));

        using (HttpResponseMessage later = await Post(client, "{\"roots\":{\"game\":{\"autoMergeTrusted\":true}}}"))
        {
            Assert.Equal(HttpStatusCode.OK, later.StatusCode);
        }

        view = JsonNode.Parse(await client.GetStringAsync(Route))!;
        Assert.True(view["roots"]!["game"]!["autoMergeTrusted"]!.GetValue<bool>());
        Assert.True(JsonNode.DeepEquals(claudeBefore, view["roots"]!["claude"]));
        Assert.Equal(["Gamma"],
            view["roots"]!["game"]!["projects"]!.AsArray().Select(item => item!.GetValue<string>()));
    }

    /// <summary>AC-3: watching needs the claude path and at least one root; the game root alone is enough.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Enabled_WithOnlyTheGameRoot_IsSaved()
    {
        using PrWatchFactory factory = NewHost(out string root, out string claude);
        File.WriteAllText(Path.Combine(factory.CreateDataFolder(), "prwatch-settings.json"), Fill(
            "{\"claudePath\":\"{claude}\",\"roots\":{\"game\":{\"path\":\"{game}\"}}}", factory.TempFolder, root, claude));
        using HttpClient client = await Start(factory);

        using HttpResponseMessage response = await Post(client, "{\"enabled\":true}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonNode view = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.True(view["enabled"]!.GetValue<bool>());
        Assert.Null(view["roots"]!["claude"]!["path"]);
    }

    // --- job 601: runs per hour 1-60 ----------------------------------------------------------------------------

    /// <summary>AC-6: a fresh settings file has 3 runs per hour; 60 is accepted and saved.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task BrakeRunsPerHour_DefaultsTo3_And60IsAcceptedAndSaved()
    {
        using PrWatchFactory factory = NewHost(out _, out _);
        using HttpClient client = await Start(factory);
        using (JsonDocument fresh = JsonDocument.Parse(await client.GetStringAsync(Route)))
        {
            Assert.Equal(3, fresh.RootElement.GetProperty("brakeRunsPerHour").GetInt32());
        }

        using HttpResponseMessage response = await Post(client, "{\"brakeRunsPerHour\":60}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument view = JsonDocument.Parse(await client.GetStringAsync(Route));
        Assert.Equal(60, view.RootElement.GetProperty("brakeRunsPerHour").GetInt32());
        using JsonDocument saved = JsonDocument.Parse(File.ReadAllBytes(SettingsFile(factory)));
        Assert.Equal(60, saved.RootElement.GetProperty("brakeRunsPerHour").GetInt32());
    }

    // --- job 1083: what a change meets in the file (AC-7, AC-14, AC-17) ----------------------------------------

    private const string SwitchOff = "{\"enabled\":false}";

    private const string Nine = "{\"pollMinutes\":9}";

    /// <summary>A stale file: a switch-off changes only <c>enabled</c> in it, any other change is refused with the path's
    /// field, and it leaves the file as it is.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("root", "roots.claude.path", true)]
    [InlineData("root", "roots.claude.path", false)]
    [InlineData("claude", "claudePath", true)]
    [InlineData("claude", "claudePath", false)]
    public void StaleFile_TakesOnlyASwitchOff(string gone, string field, bool startsOnIt)
    {
        using Kinds kinds = new();
        string valid = kinds.Valid();
        string stale = valid.Replace(gone == "root" ? kinds.Root : kinds.Claude, kinds.Folder + "/gone",
            StringComparison.Ordinal);
        File.WriteAllText(kinds.File, startsOnIt ? stale : valid);
        SettingsStore store = kinds.Open();
        File.WriteAllText(kinds.File, stale);
        Settings before = store.Current;
        Assert.Equal(!startsOnIt, before.Enabled);
        Assert.Equal(startsOnIt ? StatusError.SettingsUnreadable : null, kinds.Status.Current.LastError?.Code);

        SettingsChange refused = kinds.Change(Nine);
        Assert.Equal([field], refused.Fields);
        Assert.Null(refused.Saved);
        Assert.False(refused.SaveFailed);
        store.Look();
        Assert.Same(before, store.Current);
        Assert.Equal(stale, File.ReadAllText(kinds.File));

        Assert.NotNull(kinds.Change(SwitchOff).Saved);
        Assert.False(store.Current.Enabled);
        Assert.True(SettingsRules.Same(before with { Enabled = false }, store.Current));
        JsonObject expected = (JsonObject)JsonNode.Parse(stale)!;
        expected["enabled"] = false;
        JsonObject saved = (JsonObject)JsonNode.Parse(File.ReadAllText(kinds.File))!;
        foreach (KeyValuePair<string, JsonNode?> pair in expected.Where(pair => pair.Key != "roots"))
        {
            Assert.True(JsonNode.DeepEquals(pair.Value, saved[pair.Key]), pair.Key);
        }

        Assert.True(JsonNode.DeepEquals(expected["roots"]!["claude"], saved["roots"]!["claude"]));
        Assert.Equal(startsOnIt ? StatusError.SettingsUnreadable : null, kinds.Status.Current.LastError?.Code);
    }

    /// <summary>AC-7: projects and a reviewer mode that are gone make the file unusable, and still a switch-off is saved with
    /// the values in memory.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void SwitchOff_IsSaved_AlsoWhenAStoredProjectAndModeAreGone()
    {
        using Kinds kinds = new();
        File.WriteAllText(kinds.File, kinds.Valid());
        SettingsStore store = kinds.Open();
        Settings before = store.Current;
        Directory.Delete(Path.Combine(kinds.Root, "Beta"), recursive: true);
        File.WriteAllText(Path.Combine(kinds.Root, "factory", "modes.json"), "{}");

        Assert.Equal(["roots.claude.projects", "roots.claude.reviewerMode"], kinds.Change(Nine).Fields);
        Assert.NotNull(kinds.Change(SwitchOff).Saved);

        Assert.True(SettingsRules.Same(before with { Enabled = false }, store.Current));
        JsonNode saved = JsonNode.Parse(File.ReadAllText(kinds.File))!;
        Assert.False(saved["enabled"]!.GetValue<bool>());
        Assert.Equal("cheap", saved["roots"]!["claude"]!["reviewerMode"]!.GetValue<string>());
        Assert.Equal(kinds.Root, saved["roots"]!["claude"]!["path"]!.GetValue<string>());
    }

    /// <summary>A missing file: the settings in memory are written with the change.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingFile_GetsTheSettingsInMemory(bool startsOnIt)
    {
        using Kinds kinds = new();
        if (!startsOnIt)
        {
            File.WriteAllText(kinds.File, kinds.Valid());
        }

        SettingsStore store = kinds.Open();
        File.Delete(kinds.File);
        Settings before = store.Current;
        Assert.Equal(kinds.Root, before.Roots.Claude.Path);
        store.Look();
        Assert.Same(before, store.Current);

        Assert.NotNull(kinds.Change(Nine).Saved);

        Assert.True(SettingsRules.Same(before with { PollMinutes = 9 }, kinds.Read()));
        Assert.Null(kinds.Status.Current.LastError);
    }

    /// <summary>An unusable file is replaced by a valid change, with the values in memory; <c>paths</c> then works on
    /// it.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("{not json", true)]
    [InlineData("{not json", false)]
    [InlineData("{\"pollMinutes\":999}", true)]
    [InlineData("{\"pollMinutes\":999}", false)]
    public void UnusableFile_IsReplacedByAValidChange(string content, bool startsOnIt)
    {
        using Kinds kinds = new();
        File.WriteAllText(kinds.File, startsOnIt ? content : kinds.Valid());
        SettingsStore store = kinds.Open();
        File.WriteAllText(kinds.File, content);
        Settings before = store.Current;
        store.Look();
        Assert.Same(before, store.Current);
        Assert.Equal(["pollMinutes"], kinds.Change("{\"pollMinutes\":0}").Fields);
        Assert.Equal(content, File.ReadAllText(kinds.File));

        Assert.NotNull(kinds.Change(Nine).Saved);

        Assert.True(SettingsRules.Same(before with { PollMinutes = 9 }, kinds.Read()));
        Assert.Null(kinds.Status.Current.LastError);
        string other = TestFactoryRoot.Create(Directory.CreateDirectory(Path.Combine(kinds.Folder, "other")).FullName);
        Assert.Equal(0, new PathsCommand(new StringReader("y\n"), TextWriter.Null, kinds.Clock).Run(
            [PathsCommand.Name, "--claude-root", other, "--TokenFile", Path.Combine(kinds.Data, "access-token")]));
        Assert.Equal(other, kinds.Read().Roots.Claude.Path);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(true, SwitchOff)]
    [InlineData(false, SwitchOff)]
    [InlineData(true, Nine)]
    [InlineData(false, Nine)]
    public void LinkedFile_IsNeitherReadNorWritten(bool startsOnIt, string body)
    {
        using Kinds kinds = new();
        string target = Path.Combine(kinds.Folder, "target.json");
        File.WriteAllText(target, kinds.Valid());
        if (startsOnIt)
        {
            File.CreateSymbolicLink(kinds.File, target);
        }
        else
        {
            File.WriteAllText(kinds.File, kinds.Valid());
        }

        SettingsStore store = kinds.Open();
        if (!startsOnIt)
        {
            File.Delete(kinds.File);
            File.CreateSymbolicLink(kinds.File, target);
        }

        Settings before = store.Current;
        Assert.Equal(!startsOnIt, before.Enabled);

        Assert.True(kinds.Change(body).SaveFailed);

        store.Look();
        Assert.Same(before, store.Current);
        Assert.Equal(target, new FileInfo(kinds.File).LinkTarget);
        Assert.Equal(kinds.Valid(), File.ReadAllText(target));
    }

    /// <summary>AC-17: the volume of a stale path is mounted: the next look takes the file up, without a save.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void StaleFileThatBecomesValid_IsUsedAfterTheNextLook()
    {
        using Kinds kinds = new();
        string away = kinds.Root + "-away";
        Directory.Move(kinds.Root, away);
        File.WriteAllText(kinds.File, kinds.Valid());
        SettingsStore store = kinds.Open();
        store.StartLooking();
        int changes = 0;
        store.Changed += (_, _) => changes++;
        kinds.Clock.Advance(SettingsStore.LookInterval);
        Assert.False(store.Current.Enabled);
        Assert.Equal(StatusError.SettingsUnreadable, kinds.Status.Current.LastError?.Code);

        Directory.Move(away, kinds.Root);
        kinds.Clock.Advance(SettingsStore.LookInterval);

        Assert.True(store.Current.Enabled);
        Assert.Equal(17, store.Current.PollMinutes);
        Assert.Equal(1, changes);
        Assert.Null(kinds.Status.Current.LastError);
        Assert.Equal(kinds.Valid(), File.ReadAllText(kinds.File));
    }

    /// <summary>AC-14: a valid file of either shape loads with its values; looking at it again raises nothing.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(true)]
    [InlineData(false)]
    public void AValidFile_KeepsItsValues_AndRaisesNoChange(bool oldShape)
    {
        using Kinds kinds = new();
        File.WriteAllText(kinds.File, oldShape
            ? Fill("""
                {"enabled":true,"factoryRoot":"{root}","projects":["Beta"],"reviewerMode":"cheap",
                 "autoReviewTrusted":false,"autoMergeTrusted":true,"pollMinutes":17,"claudePath":"{claude}"}
                """, kinds.Folder, kinds.Root, kinds.Claude)
            : kinds.Valid());
        SettingsStore store = kinds.Open();
        store.StartLooking();
        store.Changed += (_, _) => Assert.Fail("Changed was raised.");

        kinds.Clock.Advance(SettingsStore.LookInterval);
        kinds.Clock.Advance(SettingsStore.LookInterval);

        RootSettings claude = store.Current.Roots.Claude;
        Assert.True(store.Current.Enabled);
        Assert.Equal(17, store.Current.PollMinutes);
        Assert.Equal(kinds.Claude, store.Current.ClaudePath);
        Assert.Equal(kinds.Root, claude.Path);
        Assert.Equal(["Beta"], claude.Projects);
        Assert.Equal("cheap", claude.ReviewerMode);
        Assert.False(claude.AutoReviewTrusted);
        Assert.True(claude.AutoMergeTrusted);
        Assert.Null(store.Current.Roots.Game.Path);
        Assert.True(SettingsRules.Same(store.Current, kinds.Read()));
        Assert.Null(kinds.Status.Current.LastError);
    }

    /// <summary>The store's second guard behind <see cref="WorkerLink"/>: a change that adds a root can't turn its
    /// auto-merge on.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void AChangeThatAddsARoot_CantTurnItsAutoMergeOn()
    {
        using Kinds kinds = new();
        File.WriteAllText(kinds.File, kinds.Valid());
        TestFactoryRoot.CreateGame(kinds.Folder);
        kinds.Open();
        byte[] before = File.ReadAllBytes(kinds.File);

        SettingsChange refused = kinds.Change(Fill(
            "{\"roots\":{\"game\":{\"path\":\"{game}\",\"autoMergeTrusted\":true}}}", kinds.Folder, kinds.Root, kinds.Claude));

        Assert.Null(refused.Saved);
        Assert.Equal(["roots.game.autoMergeTrusted"], refused.Fields);
        Assert.Equal(before, File.ReadAllBytes(kinds.File));
    }

    /// <summary>A data folder with a factory root and a <c>claude</c> of its own, and one store on it with a fake
    /// clock.</summary>
    private sealed class Kinds : IDisposable
    {
        private SettingsStore? store;

        public Kinds()
        {
            Folder = Path.Combine(Path.GetTempPath(), "prwatch-kinds-" + Guid.NewGuid().ToString("N"));
            Data = Directory.CreateDirectory(Path.Combine(Folder, "data")).FullName;
            Root = TestFactoryRoot.Create(Folder);
            Claude = TestFactoryRoot.FakeClaude(Folder);
            File = Path.Combine(Data, "prwatch-settings.json");
            Status = new StatusStore(Data, Clock);
        }

        public string Folder { get; }

        public string Data { get; }

        public string Root { get; }

        public string Claude { get; }

        public string File { get; }

        public FakeClock Clock { get; } = new(FakeClock.DefaultNow);

        public StatusStore Status { get; }

        /// <summary>Valid settings with watching on and values of their own.</summary>
        public string Valid()
        {
            return Fill("""
                {"enabled":true,"pollMinutes":17,"claudePath":"{claude}","roots":{"claude":{"path":"{root}",
                 "projects":["Beta"],"reviewerMode":"cheap","autoReviewTrusted":false,"autoMergeTrusted":true}}}
                """, Folder, Root, Claude);
        }

        public SettingsStore Open()
        {
            return store = new SettingsStore(Data, Root, Status, Clock);
        }

        public SettingsChange Change(string body)
        {
            using JsonDocument document = JsonDocument.Parse(body);
            return store!.Change(document.RootElement);
        }

        public Settings Read()
        {
            SettingsRead read = new SettingsFile(Data, Clock).Read();
            Assert.Equal(SettingsFileKind.Valid, read.Kind);
            return read.Values!;
        }

        public void Dispose()
        {
            store?.Dispose();
            Directory.Delete(Folder, recursive: true);
        }
    }

    private static PrWatchFactory NewHost(out string root, out string claude)
    {
        PrWatchFactory factory = new();
        root = TestFactoryRoot.Create(factory.TempFolder);
        TestFactoryRoot.CreateGame(factory.TempFolder);
        claude = TestFactoryRoot.FakeClaude(factory.TempFolder);
        factory.FactoryRoot = root;
        return factory;
    }

    /// <summary>Starts the host and returns a token client.</summary>
    private static async Task<HttpClient> Start(PrWatchFactory factory)
    {
        using (HttpClient anonymous = factory.CreateClient())
        {
            using HttpResponseMessage health = await anonymous.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        return factory.CreateTokenClient();
    }

    private static Task<HttpResponseMessage> Post(HttpClient client, string body)
    {
        return client.PostAsync(Route, new StringContent(body, Encoding.UTF8, "application/json"));
    }

    private static string SettingsFile(PrWatchFactory factory)
    {
        return Path.Combine(factory.DataFolder, "prwatch-settings.json");
    }

    private static string Fill(string template, string temp, string root, string claude)
    {
        return template
            .Replace("{temp}", Escape(temp), StringComparison.Ordinal)
            .Replace("{root}", Escape(root), StringComparison.Ordinal)
            .Replace("{game}", Escape(Path.Combine(temp, "game-root")), StringComparison.Ordinal)
            .Replace("{claude}", Escape(claude), StringComparison.Ordinal);
    }

    private static string Escape(string path)
    {
        return JsonSerializer.Serialize(path)[1..^1];
    }

    private static JsonObject Defaults(string? root)
    {
        bool known = root is not null;
        return new JsonObject
        {
            ["enabled"] = false,
            ["roots"] = new JsonObject
            {
                ["claude"] = RootView(root, known ? new JsonArray("Alpha", "Beta", "factory") : new JsonArray()),
                ["game"] = RootView(null, new JsonArray()),
            },
            ["pollMinutes"] = 5,
            ["quietMinutes"] = 10,
            ["maxBudgetUsd"] = 2.0,
            ["brakeFiveHourPercent"] = 60,
            ["brakeSevenDayPercent"] = 80,
            ["brakeFiveHourUsd"] = 5.0,
            ["brakeSevenDayUsd"] = 25.0,
            ["brakeRunsPerHour"] = 3,
            ["claudePath"] = null,
        };
    }

    /// <summary>The default view of one root: its path, and the derived values of the test roots' modes.</summary>
    private static JsonObject RootView(string? path, JsonArray knownProjects)
    {
        bool known = path is not null;
        return new JsonObject
        {
            ["path"] = path,
            ["projects"] = null,
            ["reviewerMode"] = null,
            ["autoReviewTrusted"] = true,
            ["autoMergeTrusted"] = false,
            ["effectiveMode"] = known ? "quality" : null,
            ["effectiveModel"] = known ? "sonnet" : null,
            ["knownProjects"] = knownProjects,
            ["knownModes"] = known ? new JsonArray("cheap", "quality") : new JsonArray(),
        };
    }

    /// <summary>Same keys in the same order, and equal values (numbers compared as numbers).</summary>
    private static void AssertJson(JsonNode expected, string actual)
    {
        JsonObject parsed = (JsonObject)JsonNode.Parse(actual)!;
        JsonObject wanted = (JsonObject)JsonNode.Parse(expected.ToJsonString())!;
        Assert.Equal(wanted.Select(pair => pair.Key), parsed.Select(pair => pair.Key));
        foreach (KeyValuePair<string, JsonNode?> pair in wanted)
        {
            JsonNode? value = parsed[pair.Key];
            if (pair.Value is JsonValue number && number.GetValueKind() == JsonValueKind.Number)
            {
                Assert.Equal(number.GetValue<double>(), value!.GetValue<double>());
            }
            else
            {
                Assert.True(JsonNode.DeepEquals(pair.Value, value), pair.Key + ": " + value?.ToJsonString());
            }
        }
    }
}
