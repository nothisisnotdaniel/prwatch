using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>The page side alone (story 112): the app without a factory folder and without any worker service, with a
/// stand-in <see cref="IWorkerLink"/>. Every page route answers from the stand-in's state, and each tap and settings
/// change reaches it exactly once with the client's own bytes. Each test has its own host and temp folder.</summary>
public sealed class PageOnlyTests
{
    private static readonly string[] WorkerFiles =
        [SettingsStore.FileName, StatusStore.FileName, UsageLedger.FileName, UpdateLock.FolderName];

    public static TheoryData<string, string> Taps => new()
    {
        { PrWatchApp.ReviewRoute, "review" },
        { PrWatchApp.MergeRoute, "merge" },
        { PrWatchApp.CancelRoute, "cancel" },
    };

    [Fact]
    public async Task Page_WithoutAWorker_AnswersEveryRouteFromTheLink()
    {
        using Rig rig = new();
        WorkerState state = rig.Worker.State;

        string page = await rig.Client.GetStringAsync("/");
        string status = await rig.Client.GetStringAsync(PrWatchApp.StatusRoute);
        string prs = await rig.Client.GetStringAsync(PrWatchApp.PrsRoute);
        string settings = await rig.Client.GetStringAsync(PrWatchApp.SettingsRoute);
        string limits = await rig.Client.GetStringAsync(PrWatchApp.LimitsRoute);

        Assert.Contains("PRWatch", page, StringComparison.Ordinal);
        Assert.Equal(JsonSerializer.Serialize(state.Status, PrWatchJson.Options), status);
        Assert.Equal(PrsView.Build(state.Status, state.Settings, state.ReviewsUnavailable, state.FaceId, state.FaceId)
            .ToJsonString(), prs);
        Assert.Equal("Gamma", (string?)JsonNode.Parse(prs)!["prs"]![0]!["project"]);
        JsonNode game = JsonNode.Parse(settings)!["roots"]!["game"]!;
        Assert.Equal("cheap", (string?)game["effectiveMode"]);
        Assert.Equal("haiku", (string?)game["effectiveModel"]);
        Assert.Equal(["Gamma"], game["knownProjects"]!.AsArray().Select(name => (string?)name));
        Assert.Equal(
            JsonSerializer.Serialize(
                Limits.Build(state.Status, state.Ledger, state.Settings, LockHolder.Run,
                    rig.Factory.Clock.GetUtcNow()),
                PrWatchJson.Options),
            limits);
        rig.AssertNoWorker();
    }

    [Theory]
    [MemberData(nameof(Taps))]
    public async Task Tap_ReachesTheWorkerOnce_WithTheClientsBytes(string route, string action)
    {
        using Rig rig = new();
        rig.Worker.Request = new RequestAnswer { Accepted = LinkSamples.Request() with { Action = action } };

        using HttpResponseMessage response = await rig.Post(route, LinkSamples.RawBody);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "{\"root\":\"game\",\"action\":\"" + action + "\",\"project\":\"Gamma\",\"number\":7,\"headSha\":\""
            + LinkSamples.Sha + "\"}",
            await response.Content.ReadAsStringAsync());
        RequestCommand sent = Assert.Single(rig.Worker.Requests);
        Assert.Equal(action, sent.Action);
        Assert.Equal(LinkSamples.RawBody, sent.Body);
        Assert.Empty(rig.Worker.Changes);
        rig.AssertNoWorker();
    }

    /// <summary>Job 1090, AC-8: on one machine there is no other worker to name, whatever the query holds.</summary>
    [Theory]
    [InlineData("?worker=")]
    [InlineData("?worker=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("?worker=a&worker=b")]
    public async Task ARequestThatNamesAWorker_Is404_AndReachesNone(string query)
    {
        using Rig rig = new();
        List<HttpResponseMessage> responses = [];
        foreach (string route in new[]
        {
            PrWatchApp.StatusRoute, PrWatchApp.PrsRoute, PrWatchApp.LimitsRoute, PrWatchApp.SettingsRoute,
        })
        {
            responses.Add(await rig.Client.GetAsync(route + query));
        }

        foreach (string route in new[]
        {
            PrWatchApp.ReviewRoute, PrWatchApp.MergeRoute, PrWatchApp.CancelRoute, PrWatchApp.SettingsRoute,
        })
        {
            responses.Add(await rig.Post(route + query, LinkSamples.RawBody));
        }

        foreach (HttpResponseMessage response in responses)
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("{\"error\":\"unknown_worker\"}", await response.Content.ReadAsStringAsync());
            response.Dispose();
        }

        Assert.Empty(rig.Worker.Requests);
        Assert.Empty(rig.Worker.Changes);
        rig.AssertNoWorker();
    }

    [Theory]
    [InlineData("invalid_request", 400)]
    [InlineData("root_not_ready", 409)]
    [InlineData("stale_request", 409)]
    [InlineData("base_refused", 409)]
    [InlineData("unknown_pr", 404)]
    [InlineData("write_failed", 500)]
    public async Task RefusedTap_GivesTheCodeAsBefore(string code, int httpStatus)
    {
        Assert.Contains(code, RequestErrors.All);
        using Rig rig = new();
        rig.Worker.Request = new RequestAnswer { Error = code };

        foreach (string route in new[] { PrWatchApp.ReviewRoute, PrWatchApp.MergeRoute, PrWatchApp.CancelRoute })
        {
            using HttpResponseMessage response = await rig.Post(route, "{}"u8.ToArray());

            Assert.Equal(httpStatus, (int)response.StatusCode);
            Assert.Equal("{\"error\":\"" + code + "\"}", await response.Content.ReadAsStringAsync());
            Assert.True(response.Headers.CacheControl!.NoStore);
        }

        Assert.Equal(3, rig.Worker.Requests.Count);
        rig.AssertNoWorker();
    }

    [Fact]
    public async Task SettingsChange_ReachesTheWorkerOnce_AndAnswersTheSavedSettings()
    {
        using Rig rig = new();
        Settings saved = LinkSamples.Settings() with { PollMinutes = 13 };
        rig.Worker.Change = new SettingsAnswer { Saved = saved, Roots = LinkSamples.Roots() };

        using HttpResponseMessage response = await rig.Post(PrWatchApp.SettingsRoute, LinkSamples.RawBody);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(SettingsView.Build(saved, LinkSamples.Roots()).ToJsonString(),
            await response.Content.ReadAsStringAsync());
        Assert.Equal(LinkSamples.RawBody, Assert.Single(rig.Worker.Changes).Body);
        Assert.Empty(rig.Worker.Requests);
        rig.AssertNoWorker();
    }

    [Theory]
    [InlineData("invalid_settings", 400, "{\"error\":\"invalid_settings\",\"fields\":[\"pollMinutes\"]}")]
    [InlineData("save_failed", 500, "{\"error\":\"save_failed\"}")]
    [InlineData("paths_only_on_machine", 409, "{\"error\":\"paths_only_on_machine\"}")]
    [InlineData("remote_settings", 409, "{\"error\":\"remote_settings\"}")]
    [InlineData("devices_unreadable", 409, "{\"error\":\"devices_unreadable\"}")]
    [InlineData("no_address", 409, "{\"error\":\"no_address\"}")]
    [InlineData("face_id_no_device", 409, "{\"error\":\"face_id_no_device\"}")]
    [InlineData("machine_id_unusable", 409, "{\"error\":\"machine_id_unusable\"}")]
    [InlineData("face_id_required", 409, "{\"error\":\"face_id_required\"}")]
    [InlineData("face_id_expired", 409, "{\"error\":\"face_id_expired\"}")]
    [InlineData("face_id_refused", 409, "{\"error\":\"face_id_refused\"}")]
    public async Task RefusedSettingsChange_GivesItsCode(string code, int httpStatus, string body)
    {
        Assert.Contains(code, SettingsErrors.All);
        using Rig rig = new();
        rig.Worker.Change = new SettingsAnswer
        {
            Error = code,
            Fields = code == SettingsErrors.Invalid ? ["pollMinutes"] : [],
        };

        using HttpResponseMessage response = await rig.Post(PrWatchApp.SettingsRoute, "{}"u8.ToArray());

        Assert.Equal(httpStatus, (int)response.StatusCode);
        Assert.Equal(body, await response.Content.ReadAsStringAsync());
        Assert.Single(rig.Worker.Changes);
        rig.AssertNoWorker();
    }

    [Theory]
    [InlineData(PrWatchApp.ReviewRoute, RequestCommand.MaxBodyBytes, "{\"error\":\"invalid_request\"}")]
    [InlineData(PrWatchApp.MergeRoute, RequestCommand.MaxBodyBytes, "{\"error\":\"invalid_request\"}")]
    [InlineData(PrWatchApp.CancelRoute, RequestCommand.MaxBodyBytes, "{\"error\":\"invalid_request\"}")]
    [InlineData(PrWatchApp.SettingsRoute, 16 * 1024, "{\"error\":\"invalid_settings\",\"fields\":[]}")]
    public async Task BodyOverTheCap_Is400_WithoutACommand(string route, int cap, string error)
    {
        using Rig rig = new();
        rig.Worker.Request = new RequestAnswer { Accepted = LinkSamples.Request() };
        rig.Worker.Change = new SettingsAnswer { Saved = LinkSamples.Settings(), Roots = LinkSamples.Roots() };

        using HttpResponseMessage over = await rig.Post(route, new byte[cap + 1]);

        Assert.Equal(HttpStatusCode.BadRequest, over.StatusCode);
        Assert.Equal(error, await over.Content.ReadAsStringAsync());
        Assert.Equal(0, rig.Worker.Requests.Count + rig.Worker.Changes.Count);

        using HttpResponseMessage atTheCap = await rig.Post(route, new byte[cap]);

        Assert.Equal(HttpStatusCode.OK, atTheCap.StatusCode);
        Assert.Equal(1, rig.Worker.Requests.Count + rig.Worker.Changes.Count);
        rig.AssertNoWorker();
    }

    /// <summary>True for a service of the worker side: its type, its implementation or what its factory returns is a
    /// type of the worker's assembly.</summary>
    private static bool IsWorkerService(ServiceDescriptor service)
    {
        Type?[] types =
        [
            service.ServiceType,
            service.ImplementationType,
            service.ImplementationInstance?.GetType(),
            service.ImplementationFactory?.Method.ReturnType,
        ];
        return types.Any(type => type?.Assembly == typeof(WorkerServices).Assembly);
    }

    /// <summary>The host without a factory root, its worker services taken out and the stand-in put in.</summary>
    private sealed class Rig : IDisposable
    {
        public Rig()
        {
            Factory.TestServices = services =>
            {
                foreach (ServiceDescriptor service in services.Where(IsWorkerService).ToList())
                {
                    services.Remove(service);
                    Removed.Add(service);
                }

                services.RemoveAll<IWorkerLink>();
                services.AddSingleton<IWorkerLink>(Worker);
            };
            Client = Factory.CreateTokenClient();
        }

        public PrWatchFactory Factory { get; } = new();

        public StandInWorker Worker { get; } = new();

        public HttpClient Client { get; }

        private List<ServiceDescriptor> Removed { get; } = [];

        public async Task<HttpResponseMessage> Post(string route, byte[] body)
        {
            using ByteArrayContent content = new(body);
            content.Headers.ContentType = new("application/json");
            return await Client.PostAsync(route, content);
        }

        /// <summary>No worker service is in the host, and the data folder has none of the worker's files.</summary>
        public void AssertNoWorker()
        {
            Assert.Null(Factory.FactoryRoot);
            Assert.NotEmpty(Removed);
            foreach (Type type in PageBoundaryTests.WorkerTypes)
            {
                Assert.Null(Factory.Services.GetService(type));
            }

            Assert.DoesNotContain(Factory.Services.GetServices<IHostedService>(),
                service => service.GetType().Assembly == typeof(PrWatchApp).Assembly);
            Assert.Same(Worker, Assert.Single(Factory.Services.GetServices<IWorkerLink>()));
            string[] entries = [.. Directory.EnumerateFileSystemEntries(
                Factory.DataFolder, "*", SearchOption.AllDirectories).Select(entry => Path.GetFileName(entry))];
            Assert.Contains("access-token", entries);
            Assert.DoesNotContain(entries, entry =>
                WorkerFiles.Any(name => entry.Contains(name, StringComparison.OrdinalIgnoreCase)));
        }

        public void Dispose()
        {
            Client.Dispose();
            Factory.Dispose();
        }
    }

    /// <summary>Answers what the test set and records every command.</summary>
    private sealed class StandInWorker : IWorkerLink
    {
        public WorkerState State { get; } = LinkSamples.State();

        public RequestAnswer? Request { get; set; }

        public SettingsAnswer? Change { get; set; }

        public List<RequestCommand> Requests { get; } = [];

        public List<SettingsCommand> Changes { get; } = [];

        public Task<WorkerState> GetStateAsync()
        {
            return Task.FromResult(State);
        }

        public Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
        {
            Requests.Add(command);
            return Task.FromResult(Request!);
        }

        public Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
        {
            return Task.FromResult(new DeviceAnswer { Error = DeviceErrors.SaveFailed });
        }

        public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
        {
            Changes.Add(command);
            return Task.FromResult(Change!);
        }
    }
}
