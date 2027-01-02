using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace PRWatch.Tests;

/// <summary>RoomKit's core as PRWatch runs it: <c>/health</c>, the token gate on <c>/api/version</c>, the Host
/// check and the security headers, all in memory.</summary>
public sealed class ServerTests
{
    private const string VersionRoute = "/api/version";

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Health_ReturnsDevVersion_NoStore_AndSecurityHeaders()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"version\":\"dev\"}", await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(RoomKitApp.ContentSecurityPolicy, Header(response, "Content-Security-Policy"));
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Version_WithoutToken_Is401()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(VersionRoute);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(RoomKitApp.UnauthorizedBody, await response.Content.ReadAsStringAsync());
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Version_WithWrongToken_Is401()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");

        using HttpResponseMessage response = await client.GetAsync(VersionRoute);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(RoomKitApp.UnauthorizedBody, await response.Content.ReadAsStringAsync());
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Version_WithTheTokenFromTheTokenFile_Is200()
    {
        using PrWatchFactory factory = new();
        using HttpClient anonymous = factory.CreateClient();
        using HttpResponseMessage first = await anonymous.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using HttpClient client = factory.CreateTokenClient();

        using HttpResponseMessage response = await client.GetAsync(VersionRoute);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"version\":\"dev\"", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    /// <summary>Job 1090, AC-7: without <c>--RemoteWorkers</c> the routes for several machines don't exist.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(PrWatchApp.AllOffRoute)]
    [InlineData(PrWatchApp.RemoveWorkerRoute)]
    public async Task TheRoutesForSeveralMachines_DontExistOnOne(string route)
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateTokenClient();
        using StringContent body = new("{}", System.Text.Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await client.PostAsync(route, body);
        using HttpResponseMessage nothing = await client.PostAsync("/api/no-such-route", body);

        Assert.False(nothing.IsSuccessStatusCode);
        Assert.Equal((nothing.StatusCode, await nothing.Content.ReadAsStringAsync()),
            (response.StatusCode, await response.Content.ReadAsStringAsync()));
        Assert.Equal("{\"remote\":false,\"olderWorkerAt\":null,\"olderPageAt\":null}",
            await client.GetStringAsync(PrWatchApp.ConnectionRoute));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("127.0.0.1:8100")]
    [InlineData("localhost:8100")]
    [InlineData("0.0.0.0:8101")]
    [InlineData("evil.example")]
    public async Task OtherHost_Is421BadHost(string host)
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await SendWithHost(client, host);

        Assert.Equal(HttpStatusCode.MisdirectedRequest, response.StatusCode);
        Assert.Equal("{\"error\":\"bad_host\"}", await response.Content.ReadAsStringAsync());
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("127.0.0.1:8101")]
    [InlineData("localhost:8101")]
    public async Task OwnLoopbackHost_Passes(string host)
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await SendWithHost(client, host);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Harness_UsesItsOwnTempTokenFile_AndProduction()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();
        using HttpResponseMessage response = await client.GetAsync("/health");

        IConfiguration configuration = factory.Services.GetRequiredService<IConfiguration>();
        Assert.Equal(Path.Combine(factory.TempFolder, "PRWatch", "access-token"), configuration["TokenFile"]);
        Assert.StartsWith(Path.GetTempPath(), factory.TokenFile, StringComparison.Ordinal);
        Assert.True(File.Exists(factory.TokenFile));
        Assert.NotEmpty(factory.ReadToken());
        Assert.Equal("Production", factory.Services.GetRequiredService<IHostEnvironment>().EnvironmentName);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task PostSettings_OfAnotherField_WithAnInvalidStoredFactoryRoot_Is400NamingFactoryRoot()
    {
        using PrWatchFactory factory = new();
        factory.FactoryRoot = Path.Combine(factory.TempFolder, "missing-root");
        using (HttpClient anonymous = factory.CreateClient())
        {
            using HttpResponseMessage health = await anonymous.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        using HttpClient client = factory.CreateTokenClient();
        using StringContent body = new("{\"pollMinutes\": 6}", System.Text.Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await client.PostAsync("/api/settings", body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using System.Text.Json.JsonDocument error =
            System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_settings", error.RootElement.GetProperty("error").GetString());
        Assert.Contains("roots.claude.path",
            error.RootElement.GetProperty("fields").EnumerateArray().Select(field => field.GetString()));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Tests_NeverPostTheUpdateSettings()
    {
        // The update settings route would reach GitHub; no test may call it.
        string route = "/api/update/" + "settings";
        string folder = RepoFiles.PathOf("tests/PRWatch.Tests");
        foreach (string file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.TopDirectoryOnly))
        {
            Assert.DoesNotContain(route, File.ReadAllText(file), StringComparison.Ordinal);
        }
    }

    // --- job 552: GET /api/prs shows job, release, rework and round.reuse ------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Prs_AfterAPoll_ShowJobReleaseReworkAndReuse_AndCheckThemAgainAfterARestart()
    {
        const string Job = "123-demo-job";
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-server-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string root = TestFactoryRoot.Create(folder);
            FakeJobPy.Write(root, Path.Combine(folder, "poll-calls.jsonl"));
            JsonObject labelled = WatcherRig.Pr("Alpha", 1, round: WatcherRig.Round(2, WatcherRig.ShaA, current: true));
            labelled["job"] = Job;
            labelled["rework"] = new JsonObject { ["job"] = Job, ["command"] = "/factory rework " + Job + " --from-pr" };
            labelled["round"]!["reuse"] = new JsonObject
            {
                ["reused"] = false,
                ["reasons"] = new JsonArray("the base moved", 7, "tests changed"),
            };
            JsonObject release = WatcherRig.Pr("Beta", 2);
            release["release"] = true;
            release["job"] = "not a job";
            release["round"] = WatcherRig.Round(1, WatcherRig.ShaA, current: true);
            release["round"]!["reuse"] = new JsonObject { ["reused"] = true };
            FakeJobPy.SetOutput(root, new JsonObject
            {
                ["prs"] = new JsonArray(labelled, release),
                ["skipped"] = new JsonArray(),
            }.ToJsonString());

            using (PrWatchFactory first = new(folder, ownsFolder: false))
            {
                first.FactoryRoot = root;
                first.TestServices = services => services.AddSingleton<IReviewRunner>(new FakeReviewRunner());
                using HttpClient client = first.CreateTokenClient();
                using HttpResponseMessage health = await client.GetAsync("/health");
                await first.Services.GetRequiredService<Watcher>().PollOnceAsync(CancellationToken.None);

                using JsonDocument view = JsonDocument.Parse(await client.GetStringAsync("/api/prs"));
                JsonElement[] prs = [.. view.RootElement.GetProperty("prs").EnumerateArray()];
                Assert.Equal(2, prs.Length);
                Assert.Equal(Job, prs[0].GetProperty("job").GetString());
                Assert.False(prs[0].GetProperty("release").GetBoolean());
                Assert.Equal(
                    "{\"job\":\"" + Job + "\",\"command\":\"/factory rework " + Job + " --from-pr\"}",
                    prs[0].GetProperty("rework").GetRawText());
                Assert.Equal("{\"reused\":false,\"reasons\":[\"the base moved\",\"tests changed\"]}",
                    prs[0].GetProperty("round").GetProperty("reuse").GetRawText());
                Assert.Equal(JsonValueKind.Null, prs[1].GetProperty("job").ValueKind);
                Assert.True(prs[1].GetProperty("release").GetBoolean());
                Assert.Equal(JsonValueKind.Null, prs[1].GetProperty("rework").ValueKind);
                Assert.Equal("{\"reused\":true,\"reasons\":[]}",
                    prs[1].GetProperty("round").GetProperty("reuse").GetRawText());
            }

            // A status file changed by hand: an invalid job, rework and reuse come back as null after a restart.
            string statusFile = Path.Combine(folder, "PRWatch", StatusStore.FileName);
            JsonObject status = JsonNode.Parse(File.ReadAllText(statusFile))!.AsObject();
            JsonObject stored = status["prs"]![0]!.AsObject();
            stored["job"] = "../../secrets";
            stored["rework"] = new JsonObject { ["job"] = Job, ["command"] = "/factory rework " + Job + " --go" };
            stored["round"]!["reuse"] = new JsonObject { ["reused"] = "yes" };
            File.WriteAllText(statusFile, status.ToJsonString());

            using PrWatchFactory second = new(folder, ownsFolder: false);
            second.FactoryRoot = root;
            second.TestServices = services => services.AddSingleton<IReviewRunner>(new FakeReviewRunner());
            using HttpClient again = second.CreateTokenClient();
            using HttpResponseMessage healthAgain = await again.GetAsync("/health");

            using JsonDocument reloaded = JsonDocument.Parse(await again.GetStringAsync("/api/prs"));
            JsonElement pr = reloaded.RootElement.GetProperty("prs")[0];
            Assert.Equal(1, pr.GetProperty("number").GetInt32());
            Assert.Equal(JsonValueKind.Null, pr.GetProperty("job").ValueKind);
            Assert.Equal(JsonValueKind.Null, pr.GetProperty("rework").ValueKind);
            Assert.Equal(JsonValueKind.Null, pr.GetProperty("round").GetProperty("reuse").ValueKind);
            Assert.Equal(2, pr.GetProperty("round").GetProperty("k").GetInt32());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<HttpResponseMessage> SendWithHost(HttpClient client, string host)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "/health");
        request.Headers.Host = host;
        return await client.SendAsync(request);
    }

    private static string Header(HttpResponseMessage response, string name)
    {
        return response.Headers.TryGetValues(name, out IEnumerable<string>? values) ? string.Join(",", values) : "";
    }
}
