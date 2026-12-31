using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>Two programs with different link numbers (<c>docs/worker-link.md</c>): the page server's answer on both
/// routes, what the page and the worker say then, and that nothing passes between them. The page server is in memory
/// and the clock is a fake. Only the tests of <see cref="PageConnection.OpenAsync"/> open a port: a listener on
/// <c>127.0.0.1</c> with a free port and a fixed answer.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class LinkNumberTests : IDisposable
{
    private const string TailnetHost = "mac.tailnet.ts.net";

    private const string Tap = "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":\""
        + WatcherRig.ShaA + "\",\"consent\":true}";

    private readonly PrWatchFactory factory = new() { WithoutWorker = true };

    private readonly PageAddress address = PageAddress.Read("https://" + TailnetHost)!;

    private readonly string folder = RemoteSamples.NewFolder();

    private readonly CancellationTokenSource stop = new();

    /// <summary>The page server's link number.</summary>
    private int pageNumber = LinkProtocol.Number;

    private HttpClient? client;

    public void Dispose()
    {
        stop.Cancel();
        stop.Dispose();
        client?.Dispose();
        factory.Dispose();
        RemoteSamples.Delete(folder);
    }

    // --- both ends together ----------------------------------------------------------------------

    /// <summary>AC-2, AC-6, AC-7: both sides say which one to update, and no call, tap, setting or state
    /// passes.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(false, 2, 1)]
    [InlineData(false, 1, 2)]
    [InlineData(true, 2, 1)]
    [InlineData(true, 1, 2)]
    public async Task DifferentNumbers_DoNotConnect_AndBothSidesSayWhichOneToUpdate(bool remote, int worker, int page)
    {
        pageNumber = page;
        Start(remote);
        RemoteFiles files = new(folder);
        using ECDsa key = files.ReadOrMakeKey()!;
        if (remote)
        {
            Assert.True(files.SaveTarget(address, "studio"));
            RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        }

        MarkedWorker its = new();
        using RequestTests.CapturingLog log = new();
        using PageConnection connection = new(() => its, factory.TokenFile, DevOptions.DefaultPort,
            new FakeClock(FakeClock.DefaultNow), log.CreateLogger(""))
        {
            Number = worker,
            Files = files,
            Open = (_, token, number, _) => LinkTries.OpenAsync(factory.Server, LinkTries.Loopback, LinkProtocol.Route,
                number, headers => headers.Authorization = "Bearer " + token),
            OpenRemote = (to, number, _) => LinkTries.OpenAsync(factory.Server, to.Host, RemoteProtocol.Route, number),
        };
        Task connecting = connection.ConnectAsync(stop.Token);
        await WatcherRig.WaitFor(() => Task.FromResult(log.Lines.Count > 0), "the refusal in the worker's log");

        Assert.EndsWith(worker < page ? RemoteCommands.WorkerOlderText : RemoteCommands.PageOlderText,
            Assert.Single(log.Lines).TrimEnd(), StringComparison.Ordinal);
        DateTimeOffset now = factory.Clock.GetUtcNow();
        Assert.Equal(worker < page ? (now, null) : (null, now), await OlderAsync());
        Assert.False(connecting.IsCompleted);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await CodeAsync(PrWatchApp.StatusRoute));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await CodeAsync(PrWatchApp.ReviewRoute, Tap));
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            await CodeAsync(PrWatchApp.SettingsRoute, "{\"enabled\":true}"));
        Assert.Equal((0, 0), (its.Asked, its.Taps));

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting.WaitAsync(WatcherRig.Bound));
    }

    // --- the page server's answer ----------------------------------------------------------------

    /// <summary>AC-6, AC-7: before the WebSocket opens, always with the page's own number.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(false, "1", true)]
    [InlineData(false, "3", false)]
    [InlineData(false, "999999999", false)]
    [InlineData(false, null, true)]
    [InlineData(true, "1", true)]
    [InlineData(true, "3", false)]
    [InlineData(true, "999999999", false)]
    [InlineData(true, null, true)]
    public async Task AnotherOrNoNumber_Is409_WithThePagesNumber(bool remote, string? number, bool workerOlder)
    {
        pageNumber = 2;
        Start(remote);

        LinkRefusal refused = await RefusedAsync(remote,
            number is null ? (StringValues?)null : new StringValues(number));

        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"other_number\"}"), (refused.Status, refused.Body));
        Assert.Equal(["2"], refused.Numbers);
        DateTimeOffset now = factory.Clock.GetUtcNow();
        Assert.Equal(workerOlder ? (now, null) : (null, now), await OlderAsync());
        Assert.Null((await ViewAsync())["pairing"]);
    }

    /// <summary>AC-6: nothing changes on the page.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(false, "0")]
    [InlineData(false, "01")]
    [InlineData(false, "+1")]
    [InlineData(false, "1.0")]
    [InlineData(false, "1000000000")]
    [InlineData(false, "")]
    [InlineData(false, "1", "1")]
    [InlineData(true, "0")]
    [InlineData(true, "01")]
    [InlineData(true, "+1")]
    [InlineData(true, "1.0")]
    [InlineData(true, "1000000000")]
    [InlineData(true, "")]
    [InlineData(true, "1", "1")]
    public async Task ANumberThatIsNotValid_Is400_AndChangesNothing(bool remote, params string[] numbers)
    {
        Start(remote);
        string before = (await ViewAsync()).ToJsonString();

        LinkRefusal refused = await RefusedAsync(remote, new StringValues(numbers));

        Assert.Equal((HttpStatusCode.BadRequest, "{\"error\":\"bad_number\"}"), (refused.Status, refused.Body));
        Assert.Equal(before, (await ViewAsync()).ToJsonString());
    }

    /// <summary>AC-8: the checks before the number stay, so a browser or another host learns nothing of it.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABrowser_IsRefusedBeforeTheNumberIsLookedAt(bool remote)
    {
        Start(remote);

        LinkRefusal refused = await RefusedAsync(remote, new StringValues("7"),
            headers => headers.Origin = "https://" + TailnetHost);

        Assert.Equal((HttpStatusCode.Forbidden, "{\"error\":\"forbidden\"}"), (refused.Status, refused.Body));
        Assert.Empty(refused.Numbers);
        Assert.Equal((null, null), await OlderAsync());
    }

    // --- the worker's dial on one machine --------------------------------------------------------

    /// <summary>AC-7, AC-11, AC-12: from a real answer over HTTP. The worker sends its number and no version.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("PRWatch-Link: 2\r\n", RemoteCommands.WorkerOlderText)]
    [InlineData("", RemoteCommands.PageOlderText)]
    [InlineData("PRWatch-Link: 1\r\n", null)]
    [InlineData("PRWatch-Link: 01\r\n", null)]
    public async Task TheDialOnOneMachine_ReadsThePagesNumber(string header, string? text)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Task<string> request = AnswerAsync(listener, "HTTP/1.1 409 Conflict\r\n" + header
            + "Content-Length: 0\r\nConnection: close\r\n\r\n");
        Uri route = new("ws://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + LinkProtocol.Route);

        Exception? refused = await Record.ExceptionAsync(() =>
            PageConnection.OpenAsync(route, "abc", LinkProtocol.Number, stop.Token).WaitAsync(WatcherRig.Bound));

        Assert.Equal(text, (refused as OtherNumberException)?.Text);
        Assert.True(text is not null || refused is WebSocketException, refused?.GetType().Name);
        string sent = await request.WaitAsync(WatcherRig.Bound);
        Assert.Contains("\r\nPRWatch-Link: 1\r\n", sent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PRWatch-Version", sent, StringComparison.OrdinalIgnoreCase);
    }

    // --- helpers ---------------------------------------------------------------------------------

    /// <summary>Starts the page server with <see cref="pageNumber"/>.</summary>
    private void Start(bool remote)
    {
        factory.Settings["TailnetHost"] = TailnetHost;
        if (remote)
        {
            factory.Settings[PrWatchApp.RemoteWorkersName] = "true";
        }

        factory.TestServices = services =>
        {
            services.AddSingleton(RemoteSamples.Random());
            services.AddSingleton(provider => new LinkGate(pageNumber, provider.GetRequiredService<TimeProvider>()));
        };
        factory.CreateDataFolder();
        client = factory.CreateTokenClient();
    }

    /// <summary>The answer to a worker that sends <paramref name="number"/>, or no header for <c>null</c>.</summary>
    private Task<LinkRefusal> RefusedAsync(bool remote, StringValues? number, Action<IHeaderDictionary>? more = null)
    {
        return LinkTries.RefusedAsync(factory.Server, remote ? TailnetHost : LinkTries.Loopback,
            remote ? RemoteProtocol.Route : LinkProtocol.Route, headers =>
            {
                if (!remote)
                {
                    headers.Authorization = "Bearer " + factory.ReadToken();
                }

                if (number is { } given)
                {
                    headers[LinkProtocol.NumberHeader] = given;
                }

                more?.Invoke(headers);
            });
    }

    private async Task<JsonNode> ViewAsync()
    {
        return JsonNode.Parse(await client!.GetStringAsync(PrWatchApp.ConnectionRoute))!;
    }

    /// <summary>When a worker that is too old, and one that the page is too old for, was refused last.</summary>
    private async Task<(DateTimeOffset? Worker, DateTimeOffset? Page)> OlderAsync()
    {
        JsonNode view = await ViewAsync();
        return ((DateTimeOffset?)view["olderWorkerAt"], (DateTimeOffset?)view["olderPageAt"]);
    }

    private async Task<HttpStatusCode> CodeAsync(string route, string? body = null)
    {
        using StringContent? content = body is null ? null : new(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = content is null
            ? await client!.GetAsync(route)
            : await client!.PostAsync(route, content);
        return response.StatusCode;
    }

    /// <summary>Answers one request with <paramref name="answer"/> and gives the request's head.</summary>
    private static async Task<string> AnswerAsync(TcpListener listener, string answer)
    {
        using TcpClient caller = await listener.AcceptTcpClientAsync();
        NetworkStream stream = caller.GetStream();
        StringBuilder head = new();
        byte[] bytes = new byte[1024];
        while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            int length = await stream.ReadAsync(bytes);
            if (length == 0)
            {
                break;
            }

            head.Append(Encoding.ASCII.GetString(bytes, 0, length));
        }

        await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
        return head.ToString();
    }
}
