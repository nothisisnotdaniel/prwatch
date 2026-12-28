using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;

namespace PRWatch.Tests;

/// <summary><c>GET /api/update-result</c> (job 856, AC-3, AC-6, AC-7, AC-8, AC-10): the updater's
/// <c>update-result.json</c> and <c>last-check</c> in the data folder, read-only with the private-file checks, each
/// answer compared as exact JSON, each file byte-unchanged afterwards. Unix file modes only; CI runs on
/// macOS; each test returns at once on Windows.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class UpdateResultRouteTests
{
    private const string Route = "/api/update-result";

    private const string ResultFile = "update-result.json";

    private const string StampFile = "last-check";

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const string GoodUpdated =
        "{\"run\":\"20261125T081500Z\",\"result\":\"updated\",\"version\":\"0.2.0\",\"previous\":\"0.1.0\"}";

    private const string GoodFailed =
        "{\"run\":\"20261125T091500Z\",\"result\":\"update_failed\",\"version\":\"0.3.0-develop.7\",\"reason\":\"no_answer\"}";

    private static readonly DateTimeOffset Now = FakeClock.DefaultNow;

    [Fact]
    public async Task GoodUpdatedFile_IsOk_WithTheRunAsIso()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string body = await GetWith(factory => WritePrivate(factory, ResultFile, GoodUpdated + "\n"));

        AssertJson(
            "{\"state\":\"ok\",\"run\":\"2026-11-25T08:15:00Z\",\"result\":\"updated\",\"version\":\"0.2.0\","
            + "\"previous\":\"0.1.0\",\"reason\":null,\"lastCheck\":null,\"folder\":null}",
            body);
    }

    [Fact]
    public async Task GoodFailedFile_IsOk_WithItsReason()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string body = await GetWith(factory => WritePrivate(factory, ResultFile, GoodFailed));

        AssertJson(
            "{\"state\":\"ok\",\"run\":\"2026-11-25T09:15:00Z\",\"result\":\"update_failed\","
            + "\"version\":\"0.3.0-develop.7\",\"previous\":null,\"reason\":\"no_answer\",\"lastCheck\":null,"
            + "\"folder\":null}",
            body);
    }

    [Theory]
    [InlineData("check")]
    [InlineData("no_answer")]
    [InlineData("swap")]
    [InlineData("bootstrap_failed")]
    [InlineData("rollback_failed")]
    public async Task EveryFixedReason_IsOk(string reason)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string text = "{\"run\":\"20261125T091500Z\",\"result\":\"update_failed\",\"version\":\"1.2.3\",\"reason\":\""
            + reason + "\"}";
        string body = await GetWith(factory => WritePrivate(factory, ResultFile, text));

        JsonNode answer = JsonNode.Parse(body)!;
        Assert.Equal("ok", (string?)answer["state"]);
        Assert.Equal(reason, (string?)answer["reason"]);
    }

    [Fact]
    public async Task NoFile_IsMissing_AndAllButStateNull()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string body = await GetWith(_ => { });

        AssertJson(Empty("missing", null), body);
    }

    [Theory]
    [InlineData("unknown-reason")]
    [InlineData("extra-key")]
    [InlineData("duplicate-key")]
    [InlineData("missing-key")]
    [InlineData("bad-version")]
    [InlineData("bad-previous")]
    [InlineData("bad-run")]
    [InlineData("bad-result")]
    [InlineData("number-value")]
    [InlineData("not-object")]
    [InlineData("not-json")]
    [InlineData("not-utf8")]
    [InlineData("reason-on-updated")]
    public async Task FileOutsideTheSchema_IsRefused_WithoutItsText(string kind)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        byte[] bytes = kind switch
        {
            "unknown-reason" => Utf8(GoodFailed.Replace("no_answer", "secret_reason", StringComparison.Ordinal)),
            "extra-key" => Utf8(GoodUpdated.Replace("}", ",\"note\":\"secret\"}", StringComparison.Ordinal)),
            "duplicate-key" => Utf8(GoodUpdated.Replace("}", ",\"version\":\"0.2.0\"}", StringComparison.Ordinal)),
            "missing-key" => Utf8(GoodUpdated.Replace(",\"previous\":\"0.1.0\"", "", StringComparison.Ordinal)),
            "bad-version" => Utf8(GoodUpdated.Replace("\"0.2.0\"", "\"v0.2.0\"", StringComparison.Ordinal)),
            "bad-previous" => Utf8(GoodUpdated.Replace("\"0.1.0\"", "\"0.1\"", StringComparison.Ordinal)),
            "bad-run" => Utf8(GoodUpdated.Replace("20261125T081500Z", "20261325T081500Z", StringComparison.Ordinal)),
            "bad-result" => Utf8(GoodUpdated.Replace("\"updated\"", "\"secret\"", StringComparison.Ordinal)),
            "number-value" => Utf8(GoodUpdated.Replace("\"0.1.0\"", "1", StringComparison.Ordinal)),
            "not-object" => Utf8("[" + GoodUpdated + "]"),
            "not-json" => Utf8("secret text"),
            "not-utf8" => [.. Utf8("{\"run\":\"20261125T081500Z\",\"result\":\"updated\",\"version\":\"0.2.0\",\"previous\":\"0.1.0\",\"x\":\""), 0xFF, .. Utf8("\"}")],
            "reason-on-updated" => Utf8(GoodUpdated.Replace("\"previous\":\"0.1.0\"", "\"reason\":\"check\"",
                StringComparison.Ordinal)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        string body = await GetWith(factory => WritePrivate(factory, ResultFile, bytes));

        AssertJson(Empty("refused", null), body);
        Assert.DoesNotContain("secret", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileWithMode0644_IsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string body = await GetWith(factory =>
        {
            string path = WritePrivate(factory, ResultFile, GoodUpdated);
            File.SetUnixFileMode(path, PrivateFile | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        });

        AssertJson(Empty("refused", null), body);
    }

    [Fact]
    public async Task FileWithMode0400_IsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string body = await GetWith(factory =>
        {
            string path = WritePrivate(factory, ResultFile, GoodUpdated);
            File.SetUnixFileMode(path, UnixFileMode.UserRead);
        });

        AssertJson(Empty("refused", null), body);
    }

    [Fact]
    public async Task FileOver4KiB_IsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string padded = GoodUpdated + new string(' ', 4097 - GoodUpdated.Length);
        Assert.Equal(4097, Encoding.UTF8.GetByteCount(padded));

        string body = await GetWith(factory => WritePrivate(factory, ResultFile, padded));

        AssertJson(Empty("refused", null), body);
    }

    [Fact]
    public async Task FileOfExactly4KiB_IsOk()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string padded = GoodUpdated + new string(' ', 4096 - GoodUpdated.Length);

        string body = await GetWith(factory => WritePrivate(factory, ResultFile, padded));

        Assert.Equal("ok", (string?)JsonNode.Parse(body)!["state"]);
    }

    [Fact]
    public async Task SymlinkToAGoodFile_IsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string body = await GetWith(factory =>
        {
            string target = Path.Combine(factory.TempFolder, "elsewhere.json");
            File.WriteAllText(target, GoodUpdated);
            File.SetUnixFileMode(target, PrivateFile);
            File.CreateSymbolicLink(Path.Combine(factory.DataFolder, ResultFile), target);
        });

        AssertJson(Empty("refused", null), body);
    }

    [Fact]
    public async Task FolderInPlaceOfTheFile_IsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string body = await GetWith(factory =>
            Directory.CreateDirectory(Path.Combine(factory.DataFolder, ResultFile)));

        AssertJson(Empty("refused", null), body);
    }

    [Fact]
    public async Task DataFolderWithMode0755_IsFolderNotPrivate()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using PrWatchFactory factory = new();
        factory.CreateDataFolder();
        WritePrivate(factory, ResultFile, GoodUpdated);
        WritePrivate(factory, StampFile, Seconds(Now.AddHours(-1)) + "\n");

        using HttpClient client = factory.CreateTokenClient();
        using HttpResponseMessage first = await client.GetAsync(Route);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("ok", (string?)JsonNode.Parse(await first.Content.ReadAsStringAsync())!["state"]);

        // The host is up; only now is the folder loosened, so RoomKit's own start check is not in the way.
        const UnixFileMode Loose = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(factory.DataFolder, Loose);
        Dictionary<string, byte[]> before = Snapshot(factory.DataFolder);

        using HttpResponseMessage response = await client.GetAsync(Route);
        string body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertJson(Empty("folder_not_private", null, factory.DataFolder), body);
        JsonObject json = JsonNode.Parse(body)!.AsObject();
        Assert.Equal(factory.DataFolder, (string?)json["folder"]);
        json.Remove("folder");
        string rest = json.ToJsonString();
        Assert.DoesNotContain("755", rest, StringComparison.Ordinal);
        Assert.DoesNotContain("0755", rest, StringComparison.Ordinal);
        Assert.DoesNotContain("0.2.0", rest, StringComparison.Ordinal);
        Assert.DoesNotContain("20261125T081500Z", rest, StringComparison.Ordinal);
        Assert.Equal(Loose, File.GetUnixFileMode(factory.DataFolder));
        Dictionary<string, byte[]> after = Snapshot(factory.DataFolder);
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        foreach (KeyValuePair<string, byte[]> file in before)
        {
            Assert.Equal(file.Value, after[file.Key]);
        }
    }

    [Fact]
    public void BadFileInA0700Folder_StaysRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string folder = Path.Combine(Path.GetTempPath(), "prwatch-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(
                folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(Path.Combine(folder, ResultFile), "{\"run\":\"bad\"}");
            File.SetUnixFileMode(Path.Combine(folder, ResultFile), PrivateFile);

            AssertJson(Empty("refused", null), UpdateInfo.Read(folder, Now).ToJsonString());

            File.SetUnixFileMode(Path.Combine(folder, ResultFile), PrivateFile | UnixFileMode.GroupRead);
            File.WriteAllText(Path.Combine(folder, ResultFile), GoodUpdated);
            AssertJson(Empty("refused", null), UpdateInfo.Read(folder, Now).ToJsonString());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void DataFolderThatIsASymlink_IsRefused_AndOneWithLooseMode_IsFolderNotPrivate()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string folder = Path.Combine(Path.GetTempPath(), "prwatch-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            string real = Path.Combine(folder, "real");
            Directory.CreateDirectory(real, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(Path.Combine(real, ResultFile), GoodUpdated);
            File.SetUnixFileMode(Path.Combine(real, ResultFile), PrivateFile);
            File.WriteAllText(Path.Combine(real, StampFile), Seconds(Now.AddHours(-1)) + "\n");
            File.SetUnixFileMode(Path.Combine(real, StampFile), PrivateFile);
            string link = Path.Combine(folder, "link");
            Directory.CreateSymbolicLink(link, real);

            Assert.Equal("ok", (string?)UpdateInfo.Read(real, Now)["state"]);
            AssertJson(Empty("refused", null), UpdateInfo.Read(link, Now).ToJsonString());

            File.SetUnixFileMode(real, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            AssertJson(Empty("folder_not_private", null, real), UpdateInfo.Read(real, Now).ToJsonString());
            Assert.Null(UpdateInfo.Read(link, Now)["folder"]);
            Assert.Equal("missing", (string?)UpdateInfo.Read(Path.Combine(folder, "none"), Now)["state"]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task GoodLastCheck_IsItsTimeAsIso()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string body = await GetWith(factory =>
        {
            WritePrivate(factory, ResultFile, GoodUpdated);
            WritePrivate(factory, StampFile, Seconds(Now.AddMinutes(-42)) + "\n");
        });

        AssertJson(
            "{\"state\":\"ok\",\"run\":\"2026-11-25T08:15:00Z\",\"result\":\"updated\",\"version\":\"0.2.0\","
            + "\"previous\":\"0.1.0\",\"reason\":null,\"lastCheck\":\"2026-11-26T09:18:00Z\",\"folder\":null}",
            body);
    }

    [Fact]
    public async Task LastCheckAtNow_IsShown_AndWithAMissingResult_Too()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string body = await GetWith(factory => WritePrivate(factory, StampFile, Seconds(Now) + "\n"));

        AssertJson(Empty("missing", "2026-11-26T10:00:00Z"), body);
    }

    [Theory]
    [InlineData("future")]
    [InlineData("no-line-break")]
    [InlineData("two-line-breaks")]
    [InlineData("letters")]
    [InlineData("empty")]
    [InlineData("only-line-break")]
    [InlineData("too-long")]
    [InlineData("negative")]
    [InlineData("loose-mode")]
    [InlineData("symlink")]
    public async Task BadLastCheck_IsNull(string kind)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string body = await GetWith(factory =>
        {
            switch (kind)
            {
                case "future":
                    WritePrivate(factory, StampFile, Seconds(Now.AddSeconds(1)) + "\n");
                    break;
                case "no-line-break":
                    WritePrivate(factory, StampFile, Seconds(Now));
                    break;
                case "two-line-breaks":
                    WritePrivate(factory, StampFile, Seconds(Now) + "\n\n");
                    break;
                case "letters":
                    WritePrivate(factory, StampFile, "17x4000000\n");
                    break;
                case "empty":
                    WritePrivate(factory, StampFile, "");
                    break;
                case "only-line-break":
                    WritePrivate(factory, StampFile, "\n");
                    break;
                case "too-long":
                    WritePrivate(factory, StampFile, "0000001764151200\n");
                    break;
                case "negative":
                    WritePrivate(factory, StampFile, "-1764151200\n");
                    break;
                case "loose-mode":
                    string path = WritePrivate(factory, StampFile, Seconds(Now) + "\n");
                    File.SetUnixFileMode(path, PrivateFile | UnixFileMode.OtherRead);
                    break;
                case "symlink":
                    string target = Path.Combine(factory.TempFolder, "stamp");
                    File.WriteAllText(target, Seconds(Now) + "\n");
                    File.SetUnixFileMode(target, PrivateFile);
                    File.CreateSymbolicLink(Path.Combine(factory.DataFolder, StampFile), target);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }
        });

        AssertJson(Empty("missing", null), body);
    }

    [Fact]
    public async Task Route_NeedsTheToken_IsNoStore_AndTakesNoPost()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using PrWatchFactory factory = new();
        factory.CreateDataFolder();
        string path = WritePrivate(factory, ResultFile, GoodUpdated);
        using HttpClient anonymous = factory.CreateClient();

        using HttpResponseMessage refused = await anonymous.GetAsync(Route);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.DoesNotContain("0.2.0", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using HttpClient client = factory.CreateTokenClient();
        using HttpResponseMessage response = await client.GetAsync(Route);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        using StringContent content = new("{}", Encoding.UTF8, "application/json");
        using HttpResponseMessage posted = await client.PostAsync(Route, content);
        Assert.NotEqual(HttpStatusCode.OK, posted.StatusCode);
        Assert.Equal(GoodUpdated, File.ReadAllText(path));
    }

    // --- helpers ---------------------------------------------------------------------------------

    /// <summary>Makes the data folder, lets <paramref name="arrange"/> write into it, starts the host and returns
    /// the route's body; checks that every file in the data folder but RoomKit's own token is byte-unchanged and
    /// that no <c>settings.json</c> appeared.</summary>
    private static async Task<string> GetWith(Action<PrWatchFactory> arrange)
    {
        using PrWatchFactory factory = new();
        factory.CreateDataFolder();
        arrange(factory);
        Dictionary<string, byte[]> before = Snapshot(factory.DataFolder);

        using HttpClient client = factory.CreateTokenClient();
        using HttpResponseMessage response = await client.GetAsync(Route);
        string body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using HttpResponseMessage again = await client.GetAsync(Route);
        Assert.Equal(body, await again.Content.ReadAsStringAsync());

        Dictionary<string, byte[]> after = Snapshot(factory.DataFolder);
        foreach (KeyValuePair<string, byte[]> file in before)
        {
            Assert.True(after.TryGetValue(file.Key, out byte[]? now), file.Key);
            Assert.Equal(file.Value, now);
        }

        Assert.False(File.Exists(Path.Combine(factory.DataFolder, "settings.json")));
        return body;
    }

    /// <summary>The regular files directly in the folder (links not followed) with their bytes.</summary>
    private static Dictionary<string, byte[]> Snapshot(string folder)
    {
        Dictionary<string, byte[]> files = new(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFiles(folder))
        {
            FileInfo info = new(path);
            if (info.LinkTarget is null)
            {
                files[info.Name] = File.ReadAllBytes(path);
            }
        }

        return files;
    }

    private static string WritePrivate(PrWatchFactory factory, string name, string text)
    {
        return WritePrivate(factory, name, Utf8(text));
    }

    private static string WritePrivate(PrWatchFactory factory, string name, byte[] bytes)
    {
        string path = Path.Combine(factory.DataFolder, name);
        File.WriteAllBytes(path, bytes);
        File.SetUnixFileMode(path, PrivateFile);
        return path;
    }

    private static byte[] Utf8(string text)
    {
        return new UTF8Encoding(false).GetBytes(text);
    }

    private static string Seconds(DateTimeOffset at)
    {
        return at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Empty(string state, string? lastCheck, string? folder = null)
    {
        return new JsonObject
        {
            ["state"] = state,
            ["run"] = null,
            ["result"] = null,
            ["version"] = null,
            ["previous"] = null,
            ["reason"] = null,
            ["lastCheck"] = lastCheck,
            ["folder"] = folder,
        }.ToJsonString();
    }

    /// <summary>Exact JSON, key order included.</summary>
    private static void AssertJson(string expected, string actual)
    {
        Assert.Equal(JsonNode.Parse(expected)!.ToJsonString(), JsonNode.Parse(actual)!.ToJsonString());
    }
}
