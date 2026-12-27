using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Signed requests for a <c>game</c> root (job 1071, <c>docs/signed-requests.md</c>): the taps through the
/// page's routes, with the contract's public test key in the test's own temp folder.</summary>
public sealed partial class RequestTests
{
    private const string GamePr = "game/Kessa-2";

    /// <summary>The key folder and file as the test leaves them, with the code a local tap gets.</summary>
    public static TheoryData<string, string> BadKeys => new()
    {
        { "short", RequestErrors.KeyInvalid },
        { "uppercase", RequestErrors.KeyInvalid },
        { "extra line", RequestErrors.KeyInvalid },
        { "too large", RequestErrors.KeyInvalid },
        { "empty", RequestErrors.KeyInvalid },
        { "linked key", RequestErrors.KeyInvalid },
        { "dangling key", RequestErrors.KeyInvalid },
        { "linked folder", RequestErrors.KeyInvalid },
        { "dangling folder", RequestErrors.KeyInvalid },
        { "folder as key", RequestErrors.KeyInvalid },
        { "file as folder", RequestErrors.KeyInvalid },
        { "key 0644", RequestErrors.KeyNotPrivate },
        { "key 0610", RequestErrors.KeyNotPrivate },
        { "key 0200", RequestErrors.KeyNotPrivate },
        { "folder 0755", RequestErrors.KeyNotPrivate },
        { "folder 0000", RequestErrors.KeyNotPrivate },
    };

    /// <summary>AC-1.</summary>
    [Fact]
    public void Mac_OfTheContractsExample_IsTheContractsMac()
    {
        PrRequest request = new(
            RootKinds.Game, "review", "Example", 42, "0123456789abcdef0123456789abcdef01234567", true);

        string mac = RequestSigner.Mac(Convert.FromHexString(TestKey.Text), request, "2026-12-27T10:00:00Z",
            "00112233445566778899aabbccddeeff");

        Assert.Equal("e768d41fb12ae4da0c608626052b87a6b0d1cb6a42b340c7325f1dea2257c606", mac);
    }

    /// <summary>AC-2 and AC-8: the six keys, the shown head, the tap's time (the stored tap has the same clock read), a
    /// new nonce per tap, mode <c>0600</c> and no temp file left.</summary>
    [Theory]
    [InlineData("merge", false, "\n")]
    [InlineData("review", true, "")]
    [InlineData("review", true, "\r\n")]
    public async Task GameMergeOrConsent_WithAKey_WritesASignedFile(string action, bool consent, string lineEnd)
    {
        using Rig rig = await Rig.Start();
        string game = await rig.AddGame();
        rig.SeedPr("Kessa", 2, Sha, RootKinds.Game);
        TestKey.Write(game, TestKey.Text + lineEnd);
        HashSet<string> nonces = [];
        for (int tap = 0; tap < 2; tap++)
        {
            rig.Factory.Clock.Advance(TimeSpan.FromMilliseconds(61_234));

            using HttpResponseMessage response = await rig.Post(action, GameBody(action, consent));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            TapStatus stored = rig.Status.Current.Taps[GamePr];
            Assert.Equal(rig.Factory.Clock.GetUtcNow(), stored.At);
            Assert.Equal(stored.At.AddHours(24), stored.ExpiresAt);
            Assert.True(nonces.Add(AssertSigned(RequestFile(game), action, consent, stored.At)));
        }

        Assert.Equal(["request.json"],
            Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(RequestFile(game))!).Select(Path.GetFileName));
    }

    /// <summary>AC-3, AC-9 and AC-10: without a key, and for the taps that need none whatever the key is, the three
    /// keys.</summary>
    [Theory]
    [InlineData("merge", false, "no folder")]
    [InlineData("review", true, "no folder")]
    [InlineData("merge", false, "no key")]
    [InlineData("review", true, "no key")]
    [InlineData("review", false, "no folder")]
    [InlineData("cancel", false, "no folder")]
    [InlineData("review", false, "good")]
    [InlineData("cancel", false, "good")]
    [InlineData("review", false, "short")]
    [InlineData("cancel", false, "key 0644")]
    public async Task GameTap_ThatNeedsNoSignature_WritesTheThreeKeys(string action, bool consent, string key)
    {
        using Rig rig = await Rig.Start();
        string game = await rig.AddGame();
        rig.SeedPr("Kessa", 2, Sha, RootKinds.Game);
        TestKey.Make(game, key);

        using HttpResponseMessage response = await rig.Post(action, GameBody(action, consent));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertRequestFile(RequestFile(game), action, Sha, consent);
        Assert.Null(rig.Status.Current.Taps[GamePr].ExpiresAt);
    }

    /// <summary>AC-9: a <c>claude</c> root's files stay as they are, with a good or a bad key beside it.</summary>
    [Theory]
    [InlineData("merge", false, "good")]
    [InlineData("review", true, "good")]
    [InlineData("review", false, "good")]
    [InlineData("cancel", false, "good")]
    [InlineData("merge", false, "short")]
    public async Task ClaudeTap_IsNeverSigned(string action, bool consent, string key)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 7, Sha);
        TestKey.Make(rig.Root, key);

        using HttpResponseMessage response = await rig.Post(action, Body(action, "Alpha", 7, Sha, consent));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "{\"action\":\"" + action + "\",\"headSha\":\"" + Sha + "\",\"consent\":" + (consent ? "true" : "false") + "}",
            File.ReadAllText(Path.Combine(rig.Root, "factory", "prs", "Alpha-7", "request.json")));
    }

    /// <summary>AC-4, AC-11 and AC-12: a key that can't be used refuses the tap with its own code and changes
    /// nothing.</summary>
    [Theory]
    [MemberData(nameof(BadKeys))]
    public async Task GameMergeOrConsent_WithAKeyThatCantBeUsed_IsRefused_AndNothingChanges(string key, string code)
    {
        using Rig rig = await Rig.Start();
        string game = await rig.AddGame();
        rig.SeedPr("Kessa", 2, Sha, RootKinds.Game);
        TestKey.Make(game, key);
        try
        {
            using (HttpResponseMessage refused = await rig.Post("merge", GameBody("merge", false)))
            {
                await AssertError(refused, HttpStatusCode.Conflict, code);
            }

            Assert.False(Directory.Exists(Path.Combine(game, "factory", "prs")));
            using (HttpResponseMessage plain = await rig.Post("review", GameBody("review", false)))
            {
                Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
            }

            byte[] file = File.ReadAllBytes(RequestFile(game));
            string status = JsonSerializer.Serialize(rig.Status.Current, PrWatchJson.FileOptions);
            using (HttpResponseMessage refused = await rig.Post("review", GameBody("review", true)))
            {
                await AssertError(refused, HttpStatusCode.Conflict, code);
            }

            Assert.Equal(file, File.ReadAllBytes(RequestFile(game)));
            Assert.Equal(status, JsonSerializer.Serialize(rig.Status.Current, PrWatchJson.FileOptions));
        }
        finally
        {
            TestKey.Unlock(game);
        }
    }

    /// <summary>AC-11: another account's key or folder, and any permission for group or others, on the pure check.</summary>
    [Fact]
    public void KeyEntry_IsJudgedByKindOwnerAndMode()
    {
        const int Folder = 0x4000;
        const int Regular = 0x8000;
        const int Link = 0xA000;
        Assert.Equal(PrivateKeyRead.Read, PrivateFolder.JudgeKeyEntry(Regular | 384, 501, 501, isFolder: false));
        Assert.Equal(PrivateKeyRead.Read, PrivateFolder.JudgeKeyEntry(Regular | 256, 501, 501, isFolder: false));
        Assert.Equal(PrivateKeyRead.Read, PrivateFolder.JudgeKeyEntry(Folder | 448, 501, 501, isFolder: true));
        Assert.Equal(PrivateKeyRead.NotPrivate, PrivateFolder.JudgeKeyEntry(Regular | 384, 0, 501, isFolder: false));
        Assert.Equal(PrivateKeyRead.NotPrivate, PrivateFolder.JudgeKeyEntry(Folder | 448, 502, 501, isFolder: true));
        for (int bit = 1; bit <= 32; bit *= 2)
        {
            Assert.Equal(PrivateKeyRead.NotPrivate,
                PrivateFolder.JudgeKeyEntry(Regular | 384 | bit, 501, 501, isFolder: false));
            Assert.Equal(PrivateKeyRead.NotPrivate,
                PrivateFolder.JudgeKeyEntry(Folder | 448 | bit, 501, 501, isFolder: true));
        }

        Assert.Equal(PrivateKeyRead.Invalid, PrivateFolder.JudgeKeyEntry(Folder | 448, 501, 501, isFolder: false));
        Assert.Equal(PrivateKeyRead.Invalid, PrivateFolder.JudgeKeyEntry(Regular | 384, 501, 501, isFolder: true));
        Assert.Equal(PrivateKeyRead.Invalid, PrivateFolder.JudgeKeyEntry(Link | 384, 501, 501, isFolder: false));
    }

    /// <summary>AC-10: the key is found beside a root that is set with a slash at its end.</summary>
    [Fact]
    public async Task KeyFolder_IsBesideTheRoot_AlsoWithASlashAtItsEnd()
    {
        using Rig rig = await Rig.Start();
        string game = await rig.AddGame();
        using (StringContent change = new(new JsonObject
        {
            ["roots"] = new JsonObject { ["game"] = new JsonObject { ["path"] = game + "/" } },
        }.ToJsonString(), Encoding.UTF8, "application/json"))
        {
            using HttpResponseMessage saved = await rig.Client.PostAsync("/api/settings", change);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        rig.SeedPr("Kessa", 2, Sha, RootKinds.Game);
        TestKey.Make(game, "good");

        using HttpResponseMessage response = await rig.Post("merge", GameBody("merge", false));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertSigned(RequestFile(game), "merge", false, rig.Status.Current.Taps[GamePr].At);
        Assert.Equal(game + "-factory-keys", RequestSigner.KeyFolder(game));
        Assert.Equal(game + "-factory-keys", RequestSigner.KeyFolder(game + "//"));
        Assert.Null(RequestSigner.KeyFolder("/"));
    }

    /// <summary>AC-5: after a refused and a signed tap, a poll and the run it starts, neither the key nor the file's mac
    /// and nonce are in the log, PRWatch's own files, an answer of the page or a child's arguments, environment or
    /// input.</summary>
    [Fact]
    public async Task KeyMacAndNonce_AreInNoLogFileAnswerOrProcess()
    {
        using PrWatchFactory factory = new();
        string root = TestFactoryRoot.Create(factory.TempFolder);
        string polls = Path.Combine(factory.TempFolder, "poll-calls.jsonl");
        FakeJobPy.Write(root, polls);
        string game = TestFactoryRoot.CreateGame(factory.TempFolder);
        FakeJobPy.Write(game, polls);
        FakeJobPy.SetOutput(game, new JsonObject
        {
            ["prs"] = new JsonArray(WatcherRig.Pr("Kessa", 2, Sha, trusted: false, request: "merge")),
            ["skipped"] = new JsonArray(),
        }.ToJsonString());
        string runs = Path.Combine(factory.TempFolder, "claude-calls.jsonl");
        string claude = FakeClaude.Write(Path.Combine(factory.TempFolder, "claude-bin"), runs);
        FakeGit.UseGh(factory, Path.Combine(factory.TempFolder, "gh-bin"));
        factory.FactoryRoot = root;
        string data = factory.CreateDataFolder();
        File.WriteAllText(Path.Combine(data, SettingsStore.FileName), new JsonObject
        {
            ["enabled"] = false,
            ["factoryRoot"] = root,
            ["claudePath"] = claude,
        }.ToJsonString());
        using CapturingLog log = new();
        Action<IServiceCollection>? before = factory.TestServices;
        factory.TestServices = services =>
        {
            before?.Invoke(services);
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(log);
        };
        using HttpClient client = factory.CreateTokenClient();
        StatusStore status = factory.Services.GetRequiredService<StatusStore>();
        status.Update(previous => previous with
        {
            Prs =
            [
                new PrStatus
                {
                    Root = RootKinds.Game, Project = "Kessa", Number = 2, Title = Title, Author = Author, HeadSha = Sha,
                    HeadSeenAt = factory.Clock.GetUtcNow(), Trusted = false,
                },
            ],
        });
        using (StringContent roots = new(new JsonObject
        {
            ["roots"] = new JsonObject { ["game"] = new JsonObject { ["path"] = game } },
        }.ToJsonString(), Encoding.UTF8, "application/json"))
        {
            using HttpResponseMessage saved = await client.PostAsync("/api/settings", roots);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        StringBuilder seen = new();
        foreach (string bad in new[] { "key 0644", "extra line" })
        {
            TestKey.Make(game, bad);
            using HttpResponseMessage refused = await client.PostAsync("/api/prs/merge",
                new StringContent(GameBody("merge", false), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            seen.Append(await refused.Content.ReadAsStringAsync());
        }

        TestKey.Make(game, "good");
        using HttpResponseMessage tapped = await client.PostAsync("/api/prs/merge",
            new StringContent(GameBody("merge", false), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, tapped.StatusCode);
        using JsonDocument signed = JsonDocument.Parse(File.ReadAllBytes(RequestFile(game)));
        using (StringContent on = new("{\"enabled\":true,\"quietMinutes\":0}", Encoding.UTF8, "application/json"))
        {
            using HttpResponseMessage enabled = await client.PostAsync("/api/settings", on);
            Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        }

        await WatcherRig.WaitFor(() => Task.FromResult(
            status.Current.Runs.TryGetValue(GamePr, out RunStatus? run) && run.EndedAt is not null), "the run's end");
        seen.Append(await tapped.Content.ReadAsStringAsync());
        foreach (string route in new[] { "/api/status", "/api/prs", "/api/settings", "/api/limits" })
        {
            seen.Append(await client.GetStringAsync(route));
        }

        Assert.NotEmpty(FakeJobPy.Calls(polls));
        Assert.Single(FakeJobPy.Calls(runs));
        seen.Append(File.ReadAllText(polls)).Append(File.ReadAllText(runs)).AppendJoin('\n', log.Lines);
        foreach (string file in Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories))
        {
            seen.Append(File.ReadAllText(file));
        }

        string text = seen.ToString();
        Assert.Contains("Kessa", text, StringComparison.Ordinal);
        foreach (string secret in new[]
        {
            TestKey.Text, Convert.ToBase64String(Convert.FromHexString(TestKey.Text)),
            signed.RootElement.GetProperty("mac").GetString()!, signed.RootElement.GetProperty("nonce").GetString()!,
        })
        {
            // No Assert.DoesNotContain: its message would print the text, a child's environment included.
            Assert.False(text.Contains(secret, StringComparison.OrdinalIgnoreCase), "a secret left the worker");
        }
    }

    private static string RequestFile(string game)
    {
        return Path.Combine(game, "factory", "prs", "Kessa-2", "request.json");
    }

    private static string GameBody(string action, bool consent)
    {
        JsonObject body = (JsonObject)JsonNode.Parse(Body(action, "Kessa", 2, Sha, consent))!;
        body["root"] = RootKinds.Game;
        return body.ToJsonString();
    }

    /// <summary>Checks a signed file against a MAC made here, and returns its nonce.</summary>
    private static string AssertSigned(string file, string action, bool consent, DateTimeOffset tappedAt)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(file));
        JsonElement top = document.RootElement;
        Assert.Equal(["action", "headSha", "consent", "issuedAt", "nonce", "mac"],
            top.EnumerateObject().Select(property => property.Name));
        Assert.Equal(action, top.GetProperty("action").GetString());
        Assert.Equal(Sha, top.GetProperty("headSha").GetString());
        Assert.Equal(consent, top.GetProperty("consent").GetBoolean());
        string issuedAt = top.GetProperty("issuedAt").GetString()!;
        Assert.Equal(tappedAt.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
            issuedAt);
        string nonce = top.GetProperty("nonce").GetString()!;
        Assert.Matches("^[0-9a-f]{32}\\z", nonce);
        string[] lines =
        [
            "gamefactory-pr-request-v1", "Kessa", "2", action, Sha, consent ? "true" : "false", issuedAt, nonce,
        ];
        Assert.Equal(
            Convert.ToHexStringLower(HMACSHA256.HashData(
                Convert.FromHexString(TestKey.Text), Encoding.UTF8.GetBytes(string.Join('\n', lines)))),
            top.GetProperty("mac").GetString());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(Mode600, File.GetUnixFileMode(file));
        }

        return nonce;
    }
}
