using System.Collections.Immutable;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>The page server's end of the connection to a worker on another machine (<c>docs/remote-worker.md</c>), in
/// memory: who may open <c>/worker</c>, the proof, pairing, the place of each paired worker and what the page sees of
/// it. The clock and the random values are fakes; no test opens a port.</summary>
public sealed partial class RemoteWorkerTests : IDisposable
{
    private const string Host = "mac.tailnet.ts.net";

    private const string FirstCode = "00000001";

    private const string SecondCode = "00000002";

    private const string Tap = "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":\"" + WatcherRig.ShaA
        + "\",\"consent\":true}";

    private readonly PrWatchFactory factory = new() { WithoutWorker = true };

    private readonly ECDsa key = RemoteKeys.Create();

    private readonly ECDsa otherKey = RemoteKeys.Create();

    private readonly HttpClient client;

    private readonly PageAddress address = PageAddress.Read("https://" + Host)!;

    public RemoteWorkerTests()
    {
        factory.Settings["TailnetHost"] = Host;
        factory.Settings[PrWatchApp.RemoteWorkersName] = "true";
        factory.TestServices = services => services.AddSingleton(RemoteSamples.Random());
        factory.CreateDataFolder();
        client = factory.CreateTokenClient();
    }

    public void Dispose()
    {
        client.Dispose();
        factory.Dispose();
        key.Dispose();
        otherKey.Dispose();
    }

    // --- the route -------------------------------------------------------------------------------

    /// <summary>AC-9.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(Host, "https://" + Host, HttpStatusCode.Forbidden, "forbidden")]
    [InlineData(Host, "null", HttpStatusCode.Forbidden, "forbidden")]
    [InlineData("127.0.0.1:8101", null, HttpStatusCode.Forbidden, "forbidden")]
    [InlineData("localhost:8101", null, HttpStatusCode.Forbidden, "forbidden")]
    [InlineData("evil.example", null, HttpStatusCode.MisdirectedRequest, "bad_host")]
    [InlineData(Host, null, HttpStatusCode.BadRequest, "no_websocket")]
    public async Task TheRoute_RefusesABrowser_AnotherHost_AndAPlainRequest(string host, string? origin,
        HttpStatusCode status, string error)
    {
        using HttpClient bare = factory.CreateClient();
        using HttpRequestMessage request = new(HttpMethod.Get, RemoteProtocol.Route);
        request.Headers.Host = host;
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        using HttpResponseMessage response = await bare.SendAsync(request);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal("{\"error\":\"" + error + "\"}", await response.Content.ReadAsStringAsync());
    }

    /// <summary>AC-9: the name with its port; without a port, or with the one of HTTPS, the port may be left
    /// out.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(null, Host, true)]
    [InlineData(null, Host + ":443", true)]
    [InlineData(null, Host + ":8443", false)]
    [InlineData(443, Host, true)]
    [InlineData(8443, Host + ":8443", true)]
    [InlineData(8443, "MAC.tailnet.ts.net:8443", true)]
    [InlineData(8443, Host, false)]
    [InlineData(8443, Host + ":443", false)]
    [InlineData(8443, "other.tailnet.ts.net:8443", false)]
    [InlineData(null, "", false)]
    [InlineData(null, null, false)]
    public void TheHost_IsTheTailnetNameWithItsPort(int? port, string? given, bool allowed)
    {
        Assert.Equal(allowed, new RemoteHost(Host, port).Allows(given));
    }

    /// <summary>AC-6: with the switch there is no worker of this machine and no route for one.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task WithTheSwitch_NoWorkerIsStarted_AndItsRouteIsGone()
    {
        Assert.DoesNotContain(factory.Services.GetServices<IHostedService>(), service => service is WorkerStarter);
        Assert.Null(factory.Services.GetService<Func<IWorkerRun?>>());
        Assert.Equal(HttpStatusCode.NotFound, await Code(LinkProtocol.Route));
    }

    /// <summary>AC-6.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(null)]
    [InlineData("false")]
    public async Task WithoutTheSwitch_ThereIsNoRoute_AndThePageIsTold(string? value)
    {
        using PrWatchFactory plain = new() { WithoutWorker = true };
        plain.Settings["TailnetHost"] = Host;
        if (value is not null)
        {
            plain.Settings[PrWatchApp.RemoteWorkersName] = value;
        }

        using HttpClient page = plain.CreateTokenClient();
        using HttpRequestMessage request = new(HttpMethod.Get, RemoteProtocol.Route);
        request.Headers.Host = Host;
        using HttpResponseMessage response = await page.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("{\"remote\":false,\"olderWorkerAt\":null,\"olderPageAt\":null}",
            await page.GetStringAsync(PrWatchApp.ConnectionRoute));
        Assert.NotNull(plain.Services.GetService<Func<IWorkerRun?>>());
        using HttpClient bare = plain.CreateClient();
        using HttpResponseMessage closed = await bare.GetAsync(PrWatchApp.ConnectionRoute);
        Assert.Equal(HttpStatusCode.Unauthorized, closed.StatusCode);
    }

    /// <summary>AC-6: only the command line counts.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("false", false)]
    [InlineData("1", null)]
    [InlineData("", null)]
    public void TheSwitch_IsReadFromTheCommandLineOnly(string value, bool? expected)
    {
        Dictionary<string, string?> elsewhere = new() { [PrWatchApp.RemoteWorkersName] = "true" };
        IConfiguration without = new ConfigurationBuilder().AddInMemoryCollection(elsewhere).Build();
        IConfiguration with = new ConfigurationBuilder().AddInMemoryCollection(elsewhere)
            .AddCommandLine(["--RemoteWorkers=" + value]).Build();

        Assert.False(PrWatchApp.ServesRemoteWorkers(without));
        Assert.Equal(expected, PrWatchApp.ServesRemoteWorkers(with));
    }

    /// <summary>AC-12: both ends ping every 15 s and give up after 15 s (the worker's end:
    /// <see cref="RemoteDial.SetOptions"/>).</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public void BothEnds_PingEvery15Seconds()
    {
        TimeSpan expected = TimeSpan.FromSeconds(15);
        using ClientWebSocket worker = new();
        RemoteDial.SetOptions(worker.Options, LinkProtocol.Number);

        Assert.Equal(expected, RemoteRoute.AcceptOptions().KeepAliveInterval);
        Assert.Equal(expected, RemoteRoute.AcceptOptions().KeepAliveTimeout);
        Assert.Equal(expected, worker.Options.KeepAliveInterval);
        Assert.Equal(expected, worker.Options.KeepAliveTimeout);
    }

    // --- the proof -------------------------------------------------------------------------------

    /// <summary>AC-2, AC-9: a signature by another key, or for anything but this connection.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("key")]
    [InlineData("address")]
    [InlineData("port")]
    [InlineData("challenge")]
    [InlineData("purpose")]
    [InlineData("name")]
    [InlineData("number")]
    [InlineData("no signature")]
    [InlineData("no key")]
    [InlineData("unknown purpose")]
    [InlineData("bad name")]
    public async Task AWrongProof_IsRefused(string wrong)
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using WebSocket socket = await OpenAsync();
        RemoteChallenge challenge = (await RemoteDial.ReadAsync<RemoteChallenge>(socket, CancellationToken.None))!;
        string purpose = wrong == "unknown purpose" ? "other" : RemotePurposes.Work;
        string name = wrong == "bad name" ? "<b>" : "studio";
        string publicKey = RemoteKeys.PublicText(key);
        byte[] text = RemoteKeys.Text(
            wrong == "purpose" ? RemotePurposes.Pair : purpose,
            wrong == "address" ? "other.tailnet.ts.net:443" : wrong == "port" ? Host + ":8443" : address.Signed,
            wrong == "challenge" ? Convert.ToBase64String(new byte[32]) : challenge.Challenge,
            publicKey,
            wrong == "name" ? "other" : name,
            wrong == "number" ? LinkProtocol.Number + 1 : LinkProtocol.Number);
        await LinkSocket.SendAsync(socket, new RemoteProof
        {
            Purpose = purpose,
            Key = wrong == "no key" ? "AAAA" : publicKey,
            Name = name,
            Signature = wrong == "no signature" ? "" : RemoteKeys.Sign(wrong == "key" ? otherKey : key, text),
        }, CancellationToken.None);

        await AssertRefused(RemoteErrors.BadProof, socket);
        Assert.False((bool)(await View())["connected"]!);
    }

    /// <summary>AC-2, AC-9.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(RemotePurposes.Work)]
    [InlineData(RemotePurposes.Confirm)]
    public async Task AnUnknownKey_IsRefused(string purpose)
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));

        (WebSocket socket, RemoteNews? news) = await ProveAsync(otherKey, "studio", purpose);

        socket.Dispose();
        AssertRefused(RemoteErrors.UnknownKey, news);
    }

    // --- limits before a worker is accepted --------------------------------------------------------

    /// <summary>AC-9.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AMessageOver4KiB_EndsTheConnection()
    {
        using WebSocket socket = await OpenAsync();
        await RemoteDial.ReadAsync<RemoteChallenge>(socket, CancellationToken.None);

        await socket.SendAsync(new byte[(4 * 1024) + 1], WebSocketMessageType.Text, true, CancellationToken.None);

        await AssertEnds(socket);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, socket.CloseStatus);
    }

    /// <summary>AC-9.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AProofThatDoesntCome_EndsTheConnectionAfter10Seconds()
    {
        using WebSocket socket = await OpenAsync();
        await RemoteDial.ReadAsync<RemoteChallenge>(socket, CancellationToken.None);
        Task ending = AssertEnds(socket);

        factory.Clock.Advance(TimeSpan.FromSeconds(9.9));
        Assert.False(ending.IsCompleted);
        factory.Clock.Advance(TimeSpan.FromSeconds(0.1));

        await ending;
    }

    /// <summary>AC-9: the ninth is refused until one has gone, and an accepted worker takes none of the 8
    /// places.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AtMost8Connections_WaitForTheirProof()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using WebSocket accepted = await WorkAsync(key, "studio");
        List<WebSocket> waiting = [];
        for (int count = 0; count < RemoteRoute.MaxWaiting; count++)
        {
            waiting.Add(await OpenAsync(from: "100.64.0." + (1 + (count % 3))));
        }

        InvalidOperationException refused =
            await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(from: "100.64.0.4"));
        Assert.Contains("503", refused.Message, StringComparison.Ordinal);

        waiting[0].Abort();
        WebSocket? next = null;
        await WatcherRig.WaitFor(async () =>
        {
            try
            {
                next = await OpenAsync(from: "100.64.0.4");
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }, "a free place");
        waiting.Add(next!);
        Assert.Equal(WebSocketState.Open, accepted.State);
        waiting.ForEach(socket => socket.Dispose());
    }

    // --- pairing ---------------------------------------------------------------------------------

    /// <summary>AC-15, AC-16: the code is on the page only while its pairing runs.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task TheFirstWorker_PairsByItsCode_AndIsThenAccepted()
    {
        Assert.Equal(
            "{\"remote\":true,\"connected\":false,\"name\":null,\"lastConnectedAt\":null,\"hasState\":false,"
                + "\"pairing\":null,\"workers\":[],\"olderWorkerAt\":null,\"olderPageAt\":null}",
            await client.GetStringAsync(PrWatchApp.ConnectionRoute));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Code(PrWatchApp.PrsRoute));

        using WebSocket socket = await PairAsync(key, "studio", FirstCode);
        Assert.Equal("{\"name\":\"studio\",\"code\":\"00000001\",\"needsConfirm\":false}",
            (await View())["pairing"]!.ToJsonString());
        Assert.False(File.Exists(Path.Combine(factory.DataFolder, KnownWorkersFile.FileName)));
        RemoteNews? news = await ReplyAsync(socket, FirstCode, yes: true);

        Assert.Equal(RemoteStates.Paired, news!.State);
        Assert.Null((await View())["pairing"]);
        string file = Path.Combine(factory.DataFolder, KnownWorkersFile.FileName);
        Assert.Equal(RemoteSamples.Mode(file) == 0 ? 0 : 384, RemoteSamples.Mode(file));
        Assert.DoesNotContain(FirstCode, File.ReadAllText(file), StringComparison.Ordinal);
        using WebSocket work = await WorkAsync(key, "studio");
        Task answering = RemoteSamples.AnswerAsync(work, new MarkedWorker());
        await WatcherRig.WaitFor(async () => (bool)(await View())["hasState"]!, "the state");
        Assert.Contains(MarkedWorker.Marker, await client.GetStringAsync(PrWatchApp.PrsRoute),
            StringComparison.Ordinal);
        work.Abort();
        await answering.WaitAsync(WatcherRig.Bound);
    }

    /// <summary>AC-2, AC-11: one tick before 10 minutes the code still counts, at 10 minutes it doesn't. Job 1183: the
    /// worker answers first, so the 3 minutes for an answer don't end it.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ACode_EndsAfter10Minutes()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(otherKey, "laptop"));
        using WebSocket socket = await PairAsync(key, "studio", FirstCode);
        Assert.Equal(RemoteStates.Waiting, (await ReplyAsync(socket, FirstCode, yes: true))!.State);
        factory.Clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(1));
        Assert.NotNull((await View())["pairing"]);

        factory.Clock.Advance(TimeSpan.FromTicks(1));

        Assert.Null((await View())["pairing"]);
        AssertRefused(RemoteErrors.CodeExpired,
            await RemoteDial.ReadAsync<RemoteNews>(socket, CancellationToken.None).WaitAsync(WatcherRig.Bound));
        await AssertUnknownAsync(key);
    }

    /// <summary>AC-2, AC-11: a code that was used pairs nobody again.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AUsedCode_IsRefused()
    {
        using (WebSocket first = await PairAsync(key, "studio", FirstCode))
        {
            Assert.Equal(RemoteStates.Paired, (await ReplyAsync(first, FirstCode, yes: true))!.State);
        }

        (WebSocket confirm, RemoteNews? none) = await ProveAsync(key, "studio", RemotePurposes.Confirm);
        confirm.Dispose();
        AssertRefused(RemoteErrors.NoPairing, none);

        using WebSocket second = await PairAsync(otherKey, "laptop", SecondCode);
        AssertRefused(RemoteErrors.CodeEnded, await ReplyAsync(second, FirstCode, yes: true));
        Assert.Null((await View())["pairing"]);
        await AssertUnknownAsync(otherKey);
    }

    /// <summary>AC-11: no, or the end of its connection.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACode_EndsWithANo_OrItsConnection(bool cut)
    {
        using WebSocket socket = await PairAsync(key, "studio", FirstCode);
        if (cut)
        {
            socket.Abort();
        }
        else
        {
            AssertRefused(RemoteErrors.CodeEnded, await ReplyAsync(socket, FirstCode, yes: false));
        }

        await WatcherRig.WaitFor(async () => (await View())["pairing"] is null, "the end of the pairing");
        await AssertUnknownAsync(key);
        factory.Clock.Advance(OneMinute);
        using WebSocket next = await PairAsync(key, "studio", SecondCode);
    }

    /// <summary>AC-11.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ASecondPairing_MeanwhileIsBusy()
    {
        using WebSocket first = await PairAsync(key, "studio", FirstCode);

        (WebSocket second, RemoteNews? news) = await ProveAsync(otherKey, "laptop", RemotePurposes.Pair);

        second.Dispose();
        AssertRefused(RemoteErrors.PairingBusy, news);
        Assert.Equal(RemoteStates.Paired, (await ReplyAsync(first, FirstCode, yes: true))!.State);
    }

    /// <summary>AC-3, AC-12: the second worker's own yes isn't enough and an unknown one can't confirm it. The confirming
    /// machine's worker stays connected.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ASecondWorker_IsPairedOnlyOnceAPairedOneConfirmsIt()
    {
        using ECDsa strange = RemoteKeys.Create();
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using WebSocket work = await WorkAsync(key, "studio");
        Task answering = RemoteSamples.AnswerAsync(work, new MarkedWorker());

        using WebSocket second = await PairAsync(otherKey, "laptop", FirstCode);
        Assert.True((bool)(await View())["pairing"]!["needsConfirm"]!);
        Assert.Equal(RemoteStates.Waiting, (await ReplyAsync(second, FirstCode, yes: true))!.State);
        await AssertUnknownAsync(otherKey);
        foreach (ECDsa other in new[] { strange, otherKey })
        {
            (WebSocket refused, RemoteNews? no) = await ProveAsync(other, "laptop", RemotePurposes.Confirm);
            refused.Dispose();
            AssertRefused(RemoteErrors.UnknownKey, no);
        }

        (WebSocket confirm, RemoteNews? asked) = await ProveAsync(key, "studio", RemotePurposes.Confirm);
        Assert.Equal((RemoteStates.Confirm, "laptop", FirstCode), (asked!.State, asked.Name, asked.Code));
        Assert.Equal(RemoteStates.Paired, (await ReplyAsync(confirm, FirstCode, yes: true))!.State);
        confirm.Dispose();

        Assert.Equal(RemoteStates.Paired,
            (await RemoteDial.ReadAsync<RemoteNews>(second, CancellationToken.None).WaitAsync(WatcherRig.Bound))!.State);
        Assert.Equal(["studio", "laptop"],
            new KnownWorkersFile(factory.DataFolder).Read()!.Value.Select(worker => worker.Name));
        Assert.False(answering.IsCompleted);
        Assert.Equal("studio", (string?)(await View())["name"]);
        Assert.Equal(HttpStatusCode.Conflict, await PostCode(For(PrWatchApp.ReviewRoute, key), Tap));
        work.Abort();
        await answering.WaitAsync(WatcherRig.Bound);
    }

    /// <summary>A key that is paired already pairs again without a confirmation: only its name changes.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task APairedKey_PairsAgainUnderANewName_WithoutAConfirmation()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"),
            RemoteSamples.Known(otherKey, "laptop"));
        using WebSocket again = await PairAsync(otherKey, "travel", FirstCode);
        Assert.False((bool)(await View())["pairing"]!["needsConfirm"]!);

        Assert.Equal(RemoteStates.Paired, (await ReplyAsync(again, FirstCode, yes: true))!.State);

        Assert.Equal(["studio", "travel"],
            new KnownWorkersFile(factory.DataFolder).Read()!.Value.Select(worker => worker.Name));
    }

    /// <summary>AC-3: whatever the order, a no or a yes for another code pairs nobody.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(FirstCode, false)]
    [InlineData(SecondCode, true)]
    public async Task AConfirmation_WithANoOrAnotherCode_PairsNobody(string code, bool yes)
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using WebSocket second = await PairAsync(otherKey, "laptop", FirstCode);
        (WebSocket confirm, RemoteNews? asked) = await ProveAsync(key, "studio", RemotePurposes.Confirm);
        Assert.Equal(RemoteStates.Confirm, asked!.State);

        AssertRefused(RemoteErrors.CodeEnded, await ReplyAsync(confirm, code, yes));

        confirm.Dispose();
        if (yes)
        {
            // A yes for another code says nothing about this pairing, which goes on.
            Assert.Equal(RemoteStates.Waiting, (await ReplyAsync(second, FirstCode, yes: true))!.State);
        }
        else
        {
            await AssertRefused(RemoteErrors.CodeEnded, second);
        }

        await AssertUnknownAsync(otherKey);
    }

    // --- devices: places and lockouts (job 1183) -----------------------------------------------------

    private const string ThirdCode = "00000003";

    private const string Busy = "100.64.0.9";

    private const string Mine = "100.64.0.1";

    private const string Pairer = "100.64.0.2";

    private const string Other = "100.64.0.3";

    /// <summary>The times and limits of the story, written out so that a changed constant fails the tests.</summary>
    private static readonly TimeSpan ThreeMinutes = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1);

    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

    private const int ThreePlaces = 3;

    private const int MaxLockouts = 256;

    private const int MaxCancelCounts = 256;

    /// <summary>Job 1183, AC-1, AC-5: one address gets 3 places, also with a made-up address sent along; a paired
    /// worker at another address still connects, and its accepted connections free their places.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task OneAddress_HoldsAtMost3Places_AndAPairedWorkerElsewhereStillConnects()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        List<WebSocket> waiting = [];
        for (int count = 0; count < ThreePlaces; count++)
        {
            waiting.Add(await OpenAsync(from: Busy));
        }

        foreach (string from in new[] { Busy, Mine + ", " + Busy, Mine + "," + Busy })
        {
            InvalidOperationException refused =
                await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(from: from));
            Assert.Contains("503", refused.Message, StringComparison.Ordinal);
        }

        // More accepted connections than the 3 places: each one frees its place.
        for (int count = 0; count <= ThreePlaces; count++)
        {
            (WebSocket work, RemoteNews? news) = await ProveAsync(key, "studio", RemotePurposes.Work, Mine);
            Assert.Equal(RemoteStates.Accepted, news!.State);
            waiting.Add(work);
        }

        await WaitForMachine(key, connected: true);
        for (int count = 0; count < ThreePlaces; count++)
        {
            waiting.Add(await OpenAsync(from: Mine));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(from: Mine));
        waiting.ForEach(socket => socket.Dispose());
    }

    /// <summary>Job 1183, AC-5, AC-6: every request without a valid address is the one "no address" device.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task RequestsWithoutAValidAddress_Share3Places()
    {
        List<WebSocket> waiting = [await OpenAsync(), await OpenAsync(from: "abc"), await OpenAsync(from: "")];

        foreach (string? from in new[] { null, "1", "100.64.0.1, abc" })
        {
            InvalidOperationException refused =
                await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(from: from));
            Assert.Contains("503", refused.Message, StringComparison.Ordinal);
        }

        waiting.Add(await OpenAsync(from: Mine));
        waiting.ForEach(socket => socket.Dispose());
    }

    public static TheoryData<string[], string> Forwarded => new()
    {
        { ["100.64.0.9, 100.64.0.1"], "100.64.0.1" },
        { ["100.64.0.9,100.64.0.1"], "100.64.0.1" },
        { [" 100.64.0.1 "], "100.64.0.1" },
        { ["100.64.0.9", "100.64.0.1"], "100.64.0.1" },
        { ["100.64.0.1", "abc"], RemoteSource.None },
        { ["::ffff:100.64.0.1"], "100.64.0.1" },
        { ["fd7a:115c:a1e0::1"], "fd7a:115c:a1e0::1" },
        { ["abc"], RemoteSource.None },
        { ["1"], RemoteSource.None },
        { ["0x64.64.0.1"], RemoteSource.None },
        { ["100.64.1"], RemoteSource.None },
        { [""], RemoteSource.None },
        { ["100.64.0.1,"], RemoteSource.None },
        { ["100.64.0.1:443"], RemoteSource.None },
        { [], RemoteSource.None },
    };

    /// <summary>Job 1183, AC-6: the last entry of the last field, in its normal written form.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [MemberData(nameof(Forwarded))]
    public void TheDevice_IsTheLastForwardedAddress(string[] fields, string device)
    {
        Assert.Equal(device, RemoteSource.Of(new Microsoft.Extensions.Primitives.StringValues(fields)));
    }

    /// <summary>Job 1183, AC-3, AC-7: one tick before 3 minutes an unanswered code still counts, at 3 minutes it runs
    /// out and its device can't pair for 1 hour; another device can at once.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AnUnansweredCode_RunsOutAfter3Minutes_AndLocksItsDeviceOutFor1Hour()
    {
        using ECDsa third = RemoteKeys.Create();
        using WebSocket socket = await PairAsync(key, "studio", FirstCode, Pairer);
        factory.Clock.Advance(ThreeMinutes - TimeSpan.FromTicks(1));
        Assert.NotNull((await View())["pairing"]);

        factory.Clock.Advance(TimeSpan.FromTicks(1));

        AssertRefused(RemoteErrors.CodeExpired,
            await RemoteDial.ReadAsync<RemoteNews>(socket, CancellationToken.None).WaitAsync(WatcherRig.Bound));
        Assert.Null((await View())["pairing"]);
        await AssertLockedOutAsync(key, Pairer, OneHour, third, SecondCode, ThirdCode);
    }

    /// <summary>Job 1183, AC-3, AC-7: an answered code runs out at 10 minutes in total, and locks its device out
    /// too.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AnAnsweredCode_RunsOutAfter10Minutes_AndLocksItsDeviceOutFor1Hour()
    {
        using ECDsa third = RemoteKeys.Create();
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using WebSocket socket = await PairAsync(otherKey, "laptop", FirstCode, Pairer);
        factory.Clock.Advance(OneMinute);
        Assert.Equal(RemoteStates.Waiting, (await ReplyAsync(socket, FirstCode, yes: true))!.State);
        factory.Clock.Advance(TenMinutes - OneMinute - TimeSpan.FromTicks(1));
        Assert.NotNull((await View())["pairing"]);

        factory.Clock.Advance(TimeSpan.FromTicks(1));

        AssertRefused(RemoteErrors.CodeExpired,
            await RemoteDial.ReadAsync<RemoteNews>(socket, CancellationToken.None).WaitAsync(WatcherRig.Bound));
        await AssertLockedOutAsync(otherKey, Pairer, OneHour, third, SecondCode, ThirdCode);
        await AssertUnknownAsync(otherKey);
    }

    /// <summary>Job 1183, AC-2: after a no on a paired machine the pairing device can't pair for 1 hour, another can at
    /// once.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ANoOnAPairedMachine_LocksThePairingDeviceOutFor1Hour()
    {
        using ECDsa third = RemoteKeys.Create();
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using WebSocket second = await PairAsync(otherKey, "laptop", FirstCode, Pairer);
        (WebSocket confirm, RemoteNews? asked) = await ProveAsync(key, "studio", RemotePurposes.Confirm, Mine);
        Assert.Equal(RemoteStates.Confirm, asked!.State);

        AssertRefused(RemoteErrors.CodeEnded, await ReplyAsync(confirm, FirstCode, yes: false));
        confirm.Dispose();
        await AssertRefused(RemoteErrors.CodeEnded, second);

        await AssertLockedOutAsync(otherKey, Pairer, OneHour, third, SecondCode, ThirdCode);
        // The confirming machine's own device was not locked out.
        using ECDsa fourth = RemoteKeys.Create();
        (WebSocket mine, RemoteNews? code) = await ProveAsync(fourth, "mini", RemotePurposes.Pair, Mine);
        Assert.Equal(RemoteStates.Code, code!.State);
        mine.Dispose();
    }

    /// <summary>Job 1183, AC-2: the lockouts are in memory only; a restarted page server has none.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ARestart_ClearsTheLockouts()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using (WebSocket second = await PairAsync(otherKey, "laptop", FirstCode, Pairer))
        {
            (WebSocket confirm, _) = await ProveAsync(key, "studio", RemotePurposes.Confirm, Mine);
            AssertRefused(RemoteErrors.CodeEnded, await ReplyAsync(confirm, FirstCode, yes: false));
            confirm.Dispose();
            await AssertRefused(RemoteErrors.CodeEnded, second);
        }

        (WebSocket busy, RemoteNews? refused) = await ProveAsync(otherKey, "laptop", RemotePurposes.Pair, Pairer);
        busy.Dispose();
        AssertRefused(RemoteErrors.PairingBusy, refused);

        using PrWatchFactory restarted = new(factory.TempFolder, ownsFolder: false) { WithoutWorker = true };
        restarted.Settings["TailnetHost"] = Host;
        restarted.Settings[PrWatchApp.RemoteWorkersName] = "true";
        restarted.TestServices = services => services.AddSingleton(RemoteSamples.Random());
        (WebSocket again, RemoteNews? code) =
            await ProveAsync(otherKey, "laptop", RemotePurposes.Pair, Pairer, restarted);
        Assert.Equal((RemoteStates.Code, FirstCode), (code!.State, code.Code));
        again.Dispose();
    }

    public static TheoryData<string> OwnEnds => ["n", "other code", "after the answer", "cut"];

    /// <summary>Job 1183, AC-8: a device that ends its own pairing waits 1 minute, after its second own cancel 1 hour
    /// (the wait that ended kept the count); another device not at all.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [MemberData(nameof(OwnEnds))]
    public async Task ADeviceThatEndsItsOwnPairing_Waits1Minute_ThenLonger(string how)
    {
        using ECDsa third = RemoteKeys.Create();
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        await EndOwnPairingAsync(how, FirstCode);
        await AssertBusyAsync(otherKey, Pairer);
        using (WebSocket elsewhere = await PairAsync(third, "mini", SecondCode, Other))
        {
            elsewhere.Abort();
        }

        await WatcherRig.WaitFor(async () => (await View())["pairing"] is null, "the end of the other pairing");
        factory.Clock.Advance(OneMinute - TimeSpan.FromTicks(1));
        await AssertBusyAsync(otherKey, Pairer);
        factory.Clock.Advance(TimeSpan.FromTicks(1));

        await EndOwnPairingAsync(how, ThirdCode);
        factory.Clock.Advance(OneHour - TimeSpan.FromTicks(1));
        await AssertBusyAsync(otherKey, Pairer);
        factory.Clock.Advance(TimeSpan.FromTicks(1));
        using WebSocket again = await PairAsync(otherKey, "laptop", "00000004", Pairer);
        AssertRefused(RemoteErrors.CodeEnded, await ReplyAsync(again, "00000004", yes: false));
    }

    /// <summary>Job 1183, AC-3, AC-7 (round 2): a real timer may fire a moment before the clock reads its deadline. The
    /// code runs out anyway, with <c>code_expired</c> and the 1-hour lockout from the deadline.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("unanswered")]
    [InlineData("answered")]
    public async Task ATimerThatFiresEarly_StillEndsTheCode(string how)
    {
        using ECDsa third = RemoteKeys.Create();
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using WebSocket socket = await PairAsync(otherKey, "laptop", FirstCode, Pairer);
        TimeSpan deadline = ThreeMinutes;
        if (how == "answered")
        {
            Assert.Equal(RemoteStates.Waiting, (await ReplyAsync(socket, FirstCode, yes: true))!.State);
            factory.Clock.Advance(ThreeMinutes);
            Assert.NotNull((await View())["pairing"]);
            deadline = TenMinutes - ThreeMinutes;
        }

        factory.Clock.Lag = TimeSpan.FromMilliseconds(5);
        factory.Clock.Advance(deadline);

        AssertRefused(RemoteErrors.CodeExpired,
            await RemoteDial.ReadAsync<RemoteNews>(socket, CancellationToken.None).WaitAsync(WatcherRig.Bound));
        Assert.Null((await View())["pairing"]);
        factory.Clock.Lag = TimeSpan.Zero;
        await AssertLockedOutAsync(otherKey, Pairer, OneHour, third, SecondCode, ThirdCode);
    }

    /// <summary>Ends a pairing of <see cref="otherKey"/> from <see cref="Pairer"/> that got <paramref name="code"/> in
    /// one of the <see cref="OwnEnds"/> ways, and waits until it is over.</summary>
    private async Task EndOwnPairingAsync(string how, string code)
    {
        WebSocket socket = await PairAsync(otherKey, "laptop", code, Pairer);
        switch (how)
        {
            case "n":
                AssertRefused(RemoteErrors.CodeEnded, await ReplyAsync(socket, code, yes: false));
                break;
            case "other code":
                AssertRefused(RemoteErrors.CodeEnded, await ReplyAsync(socket, "99999999", yes: true));
                break;
            case "after the answer":
                Assert.Equal(RemoteStates.Waiting, (await ReplyAsync(socket, code, yes: true))!.State);
                AssertRefused(RemoteErrors.CodeEnded, await ReplyAsync(socket, code, yes: true));
                break;
            default:
                socket.Abort();
                break;
        }

        socket.Dispose();
        await WatcherRig.WaitFor(async () => (await View())["pairing"] is null, "the end of the pairing");
    }

    /// <summary>A pairing from <paramref name="device"/> gets <c>pairing_busy</c>.</summary>
    private async Task AssertBusyAsync(ECDsa with, string device)
    {
        (WebSocket busy, RemoteNews? refused) = await ProveAsync(with, "laptop", RemotePurposes.Pair, device);
        busy.Dispose();
        AssertRefused(RemoteErrors.PairingBusy, refused);
    }

    /// <summary>Job 1183, AC-8: the n-th own cancel of a device waits 1 minute, then 1, 2, 4, 8, 16 and at most 24
    /// hours; each wait that ends keeps the count.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public void OwnCancels_WaitLongerEachTime_UpTo24Hours()
    {
        Pairings pairings = new(new FakeKnownWorkers(), RemoteSamples.Random(), factory.Clock);
        TimeSpan[] waits = [OneMinute, OneHour, TimeSpan.FromHours(2), TimeSpan.FromHours(4), TimeSpan.FromHours(8),
            TimeSpan.FromHours(16), TimeSpan.FromHours(24), TimeSpan.FromHours(24)];
        foreach (TimeSpan wait in waits)
        {
            AssertWaits(pairings, Pairer, wait);
        }
    }

    /// <summary>Job 1183, AC-8: a count is forgotten 7 days after the device's last own cancel, not a tick
    /// before.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOwnCancelCount_IsForgottenAfter7Days(bool forgotten)
    {
        Pairings pairings = new(new FakeKnownWorkers(), RemoteSamples.Random(), factory.Clock);
        KnownWorker worker = new() { Key = "key", Name = "studio" };
        pairings.Cancel(pairings.Start(worker, Pairer, out _)!);
        factory.Clock.Advance(OneMinute);
        pairings.Cancel(pairings.Start(worker, Pairer, out _)!);
        factory.Clock.Advance(TimeSpan.FromDays(7) - (forgotten ? TimeSpan.Zero : TimeSpan.FromTicks(1)));

        AssertWaits(pairings, Pairer, forgotten ? OneMinute : TimeSpan.FromHours(2));
    }

    /// <summary>Job 1183, AC-8: a device that pairs, and a restarted page server, start the count again.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("paired")]
    [InlineData("restart")]
    public void APairingOrARestart_ClearsTheCount(string how)
    {
        FakeKnownWorkers list = new();
        Pairings pairings = new(list, RemoteSamples.Random(), factory.Clock);
        AssertWaits(pairings, Pairer, OneMinute);
        AssertWaits(pairings, Pairer, OneHour);
        if (how == "paired")
        {
            Pairing pairing = waited!;
            waited = null;
            pairings.Answer(pairing, new RemoteReply { Code = pairing.Code, Yes = true });
            Assert.True(pairing.Ended.IsCompletedSuccessfully);
            Assert.Null(pairing.Ended.Result);
            Assert.Equal(0, pairings.CancelCountDevices);
        }
        else
        {
            pairings = new Pairings(list, RemoteSamples.Random(), factory.Clock);
            waited = null;
        }

        AssertWaits(pairings, Pairer, OneMinute);
    }

    /// <summary>Job 1183, AC-8 (and review-security 2 of round 1): a device that ends its pairing at the deadline,
    /// before the timer ran, gets the 1-hour lockout of a run-out, and its count doesn't change.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("cut")]
    [InlineData("n")]
    public async Task AnOwnEndAtTheDeadline_IsARunOut(string how)
    {
        Pairings pairings = new(new FakeKnownWorkers(), RemoteSamples.Random(), factory.Clock);
        KnownWorker worker = new() { Key = "key", Name = "studio" };
        Pairing pairing = pairings.Start(worker, Pairer, out _)!;
        factory.Clock.Advance(ThreeMinutes);
        if (how == "cut")
        {
            pairings.Cancel(pairing);
        }
        else
        {
            pairings.Answer(pairing, new RemoteReply { Code = pairing.Code, Yes = false });
        }

        Assert.Equal(RemoteErrors.CodeExpired, await pairing.Ended.WaitAsync(WatcherRig.Bound));
        Assert.Equal(0, pairings.CancelCountDevices);
        factory.Clock.Advance(OneHour - TimeSpan.FromTicks(1));
        Assert.Null(pairings.Start(worker, Pairer, out string busy));
        Assert.Equal(RemoteErrors.PairingBusy, busy);
        factory.Clock.Advance(TimeSpan.FromTicks(1));
        AssertWaits(pairings, Pairer, OneMinute);
    }

    /// <summary>Job 1183, AC-11: at most 256 devices have a count: forgotten counts go first, then the one whose last
    /// own cancel is oldest.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public void TheOwnCancelCounts_HoldAtMost256Devices()
    {
        Pairings pairings = new(new FakeKnownWorkers(), RemoteSamples.Random(), factory.Clock);
        KnownWorker worker = new() { Key = "key", Name = "studio" };
        void Cancel(string device)
        {
            pairings.Cancel(pairings.Start(worker, device, out _)!);
            factory.Clock.Advance(TimeSpan.FromTicks(1));
        }

        Cancel("old");
        Cancel("older");
        factory.Clock.Advance(TimeSpan.FromDays(1));
        for (int index = 1; index < MaxCancelCounts - 1; index++)
        {
            Cancel("10.0.0." + index);
        }

        Assert.Equal(MaxCancelCounts, pairings.CancelCountDevices);
        // "old" and "older" are forgotten now, the others not yet: both go, not just the oldest.
        factory.Clock.Advance(TimeSpan.FromDays(6));
        Cancel("new");
        Assert.Equal(MaxCancelCounts - 1, pairings.CancelCountDevices);
        Cancel("newer");
        Assert.Equal(MaxCancelCounts, pairings.CancelCountDevices);
        Cancel("newest");
        Assert.Equal(MaxCancelCounts, pairings.CancelCountDevices);

        // 10.0.0.2 kept its count, so its second cancel waits 1 hour; 10.0.0.1 lost its count, and "old" its own.
        Cancel("10.0.0.2");
        Cancel("10.0.0.1");
        Cancel("old");
        factory.Clock.Advance(OneMinute);
        Assert.Null(pairings.Start(worker, "10.0.0.2", out string busy));
        Assert.Equal(RemoteErrors.PairingBusy, busy);
        Pairing first = pairings.Start(worker, "10.0.0.1", out _)!;
        Assert.NotNull(first);
        pairings.Cancel(first);
        Assert.NotNull(pairings.Start(worker, "old", out _));
    }

    /// <summary>Cancels the pairing that the last call started, or else a new one, from <paramref name="device"/>;
    /// then the device is busy one tick before <paramref name="wait"/> and starts a pairing at it, which stays running
    /// for the next call (<see cref="waited"/>; the clock stands there afterwards).</summary>
    private void AssertWaits(Pairings pairings, string device, TimeSpan wait)
    {
        KnownWorker worker = new() { Key = "key", Name = "studio" };
        Pairing? pairing = waited ?? pairings.Start(worker, device, out _);
        Assert.NotNull(pairing);
        waited = null;
        pairings.Cancel(pairing);
        factory.Clock.Advance(wait - TimeSpan.FromTicks(1));
        Assert.Null(pairings.Start(worker, device, out string busy));
        Assert.Equal(RemoteErrors.PairingBusy, busy);
        factory.Clock.Advance(TimeSpan.FromTicks(1));
        waited = pairings.Start(worker, device, out string error);
        Assert.Equal("", error);
    }

    /// <summary>The pairing that <see cref="AssertWaits"/> started last.</summary>
    private Pairing? waited;

    /// <summary>Job 1183, AC-9: a pairing that ends paired, or by a removed machine, locks nobody out.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("paired")]
    [InlineData("removed")]
    public async Task APairingThatEndsPairedOrByARemoval_LocksNobodyOut(string how)
    {
        using ECDsa third = RemoteKeys.Create();
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using (WebSocket second = await PairAsync(otherKey, "laptop", FirstCode, Pairer))
        {
            if (how == "paired")
            {
                Assert.Equal(RemoteStates.Waiting, (await ReplyAsync(second, FirstCode, yes: true))!.State);
                (WebSocket confirm, _) = await ProveAsync(key, "studio", RemotePurposes.Confirm, Mine);
                Assert.Equal(RemoteStates.Paired, (await ReplyAsync(confirm, FirstCode, yes: true))!.State);
                confirm.Dispose();
                RemoteNews? news = await RemoteDial.ReadAsync<RemoteNews>(second, CancellationToken.None)
                    .WaitAsync(WatcherRig.Bound);
                Assert.Equal(RemoteStates.Paired, news!.State);
            }
            else
            {
                Assert.Equal(HttpStatusCode.OK, (await RemoveAsync(key)).Status);
                await AssertRefused(RemoteErrors.CodeEnded, second);
            }
        }

        using WebSocket again = await PairAsync(how == "paired" ? otherKey : third, "mini", SecondCode, Pairer);
    }

    /// <summary>Job 1183, AC-9: ends by the list, and refusals before the start, lock nobody out.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("workers_unknown")]
    [InlineData("not_saved")]
    [InlineData("name_taken")]
    [InlineData("too_many_workers")]
    [InlineData("code_ended")]
    [InlineData("name_taken before the start")]
    [InlineData("too_many_workers before the start")]
    public async Task EndsByTheList_AndRefusalsBeforeTheStart_LockNobodyOut(string how)
    {
        KnownWorker studio = new() { Key = "studio-key", Name = "studio" };
        KnownWorker laptop = new() { Key = "laptop-key", Name = "laptop" };
        KnownWorker[] nineteen = [.. Enumerable.Range(0, Pairings.MaxPaired - 1)
            .Select(index => new KnownWorker { Key = "key-" + index, Name = "mac-" + index })];
        FakeKnownWorkers list = how switch
        {
            "workers_unknown" or "not_saved" or "code_ended" => new(),
            "too_many_workers" => new([studio, .. nineteen[1..]]),
            "too_many_workers before the start" => new([studio, .. nineteen]),
            _ => new(studio),
        };
        Pairings pairings = new(list, RemoteSamples.Random(), factory.Clock);
        RemoteReply yes = new() { Code = FirstCode, Yes = true };
        if (how.EndsWith("before the start", StringComparison.Ordinal))
        {
            Assert.Null(pairings.Start(how.StartsWith("name", StringComparison.Ordinal)
                ? laptop with { Name = "STUDIO" } : laptop, Pairer, out string refusal));
            Assert.Equal(how.Split(' ')[0], refusal);
        }
        else
        {
            Pairing pairing = pairings.Start(laptop, Pairer, out _)!;
            Assert.Equal(FirstCode, pairing.Code);
            switch (how)
            {
                case "workers_unknown":
                    list.Unreadable = true;
                    pairings.Answer(pairing, yes);
                    list.Unreadable = false;
                    break;
                case "not_saved":
                    list.Unsavable = true;
                    pairings.Answer(pairing, yes);
                    list.Unsavable = false;
                    break;
                case "code_ended":
                    list.Workers = [studio];
                    pairings.Answer(pairing, yes);
                    break;
                case "name_taken":
                    list.Workers = [studio with { Name = "Laptop" }];
                    pairings.Answer(pairing, yes);
                    Assert.Equal(RemoteErrors.NameTaken, pairings.Confirm(pairing, studio.Key, yes));
                    break;
                default:
                    list.Workers = [studio, .. nineteen];
                    pairings.Answer(pairing, yes);
                    Assert.Equal(RemoteErrors.TooManyWorkers, pairings.Confirm(pairing, studio.Key, yes));
                    break;
            }

            Assert.Equal(how, await pairing.Ended);
        }

        Assert.NotNull(pairings.Start(studio with { Name = "renamed" }, Pairer, out string error));
        Assert.Equal("", error);
        Assert.Equal(0, pairings.LockoutCount);
    }

    /// <summary>Job 1183, AC-11: at most 256 devices stay locked out: expired entries go first, then the one that ends
    /// soonest.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public void TheLockouts_HoldAtMost256Devices()
    {
        Pairings pairings = new(new FakeKnownWorkers(), RemoteSamples.Random(), factory.Clock);
        KnownWorker worker = new() { Key = "key", Name = "studio" };
        void LockOut(string device)
        {
            pairings.Cancel(pairings.Start(worker, device, out _)!);
            factory.Clock.Advance(TimeSpan.FromTicks(1));
        }

        // A device that isn't locked out starts a pairing, so that check comes last.
        bool IsLockedOut(string device)
        {
            if (pairings.Start(worker, device, out string error) is not null)
            {
                return false;
            }

            Assert.Equal(RemoteErrors.PairingBusy, error);
            return true;
        }

        LockOut("old");
        factory.Clock.Advance(OneMinute);
        for (int index = 1; index < MaxLockouts; index++)
        {
            LockOut("10.0.0." + index);
        }

        Assert.Equal(MaxLockouts, pairings.LockoutCount);

        LockOut("new");
        Assert.Equal(MaxLockouts, pairings.LockoutCount);
        Assert.True(IsLockedOut("10.0.0.1"));
        Assert.True(IsLockedOut("new"));

        LockOut("newer");
        Assert.Equal(MaxLockouts, pairings.LockoutCount);
        Assert.True(IsLockedOut("10.0.0.2"));
        Assert.True(IsLockedOut("newer"));
        Assert.False(IsLockedOut("10.0.0.1"));
    }

    /// <summary>After a lockout of <paramref name="device"/> for <paramref name="lockout"/>: busy one tick before its
    /// end, a code at it; another device gets <paramref name="otherCode"/> at once.</summary>
    private async Task AssertLockedOutAsync(ECDsa with, string device, TimeSpan lockout, ECDsa other,
        string otherCode, string nextCode)
    {
        (WebSocket busy, RemoteNews? refused) = await ProveAsync(with, "laptop", RemotePurposes.Pair, device);
        busy.Dispose();
        AssertRefused(RemoteErrors.PairingBusy, refused);
        using (WebSocket elsewhere = await PairAsync(other, "mini", otherCode, Other))
        {
            AssertRefused(RemoteErrors.CodeEnded, await ReplyAsync(elsewhere, otherCode, yes: false));
        }

        factory.Clock.Advance(lockout - TimeSpan.FromTicks(1));
        (WebSocket still, RemoteNews? stillRefused) = await ProveAsync(with, "laptop", RemotePurposes.Pair, device);
        still.Dispose();
        AssertRefused(RemoteErrors.PairingBusy, stillRefused);

        factory.Clock.Advance(TimeSpan.FromTicks(1));
        using WebSocket again = await PairAsync(with, "laptop", nextCode, device);
        // Ended here, so that no pairing runs on after this check.
        AssertRefused(RemoteErrors.CodeEnded, await ReplyAsync(again, nextCode, yes: false));
    }

    // --- workers.json ----------------------------------------------------------------------------

    public static TheoryData<string> BadEntries => [.. RemoteSamples.BadEntries];

    /// <summary>AC-10.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [MemberData(nameof(BadEntries))]
    public async Task WorkersThatCantBeRead_AreUnknown_AndEverythingIsRefused(string how)
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        RemoteSamples.Spoil(factory.DataFolder, KnownWorkersFile.FileName, how);

        Assert.Null(new KnownWorkersFile(factory.DataFolder).Read());
        foreach (string purpose in RemotePurposes.All)
        {
            (WebSocket socket, RemoteNews? news) = await ProveAsync(key, "studio", purpose);
            socket.Dispose();
            AssertRefused(RemoteErrors.WorkersUnknown, news);
        }
    }

    /// <summary>AC-10: a list that isn't one of paired workers.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("{\"workers\":[{\"key\":\"AAAA\",\"name\":\"studio\"}]}")]
    [InlineData("{\"workers\":[{\"key\":\"KEY\",\"name\":\"<b>\"}]}")]
    [InlineData("{\"workers\":[{\"key\":\"KEY\",\"name\":\"a\"},{\"key\":\"KEY\",\"name\":\"b\"}]}")]
    [InlineData("{\"workers\":[null]}")]
    [InlineData("{\"workers\":null}")]
    [InlineData("{}")]
    [InlineData("")]
    public void AnInvalidList_IsUnknown(string text)
    {
        RemoteSamples.SaveKnown(factory.DataFolder);
        Assert.Empty(new KnownWorkersFile(factory.DataFolder).Read()!.Value);

        File.WriteAllText(Path.Combine(factory.DataFolder, KnownWorkersFile.FileName),
            text.Replace("KEY", RemoteKeys.PublicText(key), StringComparison.Ordinal));

        Assert.Null(new KnownWorkersFile(factory.DataFolder).Read());
    }

    /// <summary>AC-10: a list that breaks between the code and the yes.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AListThatBreaksWhileACodeIsOpen_PairsNobody()
    {
        using WebSocket socket = await PairAsync(key, "studio", FirstCode);
        File.WriteAllText(Path.Combine(factory.DataFolder, KnownWorkersFile.FileName), "{");

        AssertRefused(RemoteErrors.WorkersUnknown, await ReplyAsync(socket, FirstCode, yes: true));
    }

    // --- the connected worker ----------------------------------------------------------------------

    /// <summary>AC-9, AC-12: another machine keeps its own connection.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task OneWorkerIsConnected_AndTheSameKeyTakesItsOwnPlace()
    {
        SaveBoth();
        using WebSocket first = await WorkAsync(key, "studio");
        Task firstEnds = RemoteSamples.AnswerAsync(first, new MarkedWorker());
        MachineWorker laptop = new("LaptopOnly");
        using WebSocket other = await ConnectAsync(otherKey, "laptop", laptop);
        Assert.False(firstEnds.IsCompleted);

        // As after sleep: the page server still holds the old connection.
        using WebSocket second = await WorkAsync(key, "studio");
        MarkedWorker worker = new();
        Task secondEnds = RemoteSamples.AnswerAsync(second, worker);
        await firstEnds.WaitAsync(WatcherRig.Bound);
        await WatcherRig.WaitFor(
            async () => await PostCode(For(PrWatchApp.ReviewRoute, key), Tap) == HttpStatusCode.Conflict,
            "a tap on the new connection");
        Assert.Equal(1, worker.Taps);
        Assert.True((bool)(await Machine(key))!["connected"]!);
        Assert.Equal(WebSocketState.Open, other.State);
        Assert.Empty(laptop.Taps);

        second.Abort();
        await secondEnds.WaitAsync(WatcherRig.Bound);
        await WaitForMachine(key, connected: false);
        Assert.True((bool)(await Machine(otherKey))!["connected"]!);
        Assert.Equal(HttpStatusCode.Conflict, await PostCode(For(PrWatchApp.ReviewRoute, otherKey), Tap));
    }

    /// <summary>AC-4: the last state and time stay, taps and settings are refused, and the state is asked for every
    /// 60 s while connected.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AWorkerThatIsAway_LeavesItsLastState_AndTapsAreRefused()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        MarkedWorker worker = new();
        using WebSocket work = await WorkAsync(key, "studio");
        Task answering = RemoteSamples.AnswerAsync(work, worker);
        await WatcherRig.WaitFor(() => Task.FromResult(worker.Asked == 1), "the first question");
        await WatcherRig.WaitFor(async () => (bool)(await View())["hasState"]!, "the state");
        await WatcherRig.WaitFor(() =>
        {
            factory.Clock.Advance(RemoteMachine.StateEvery);
            return Task.FromResult(worker.Asked > 1);
        }, "the next question");
        Assert.Null((await View())["lastConnectedAt"]);

        work.Abort();
        await answering.WaitAsync(WatcherRig.Bound);
        await WatcherRig.WaitFor(async () => !(bool)(await View())["connected"]!, "the end of the connection");
        JsonNode view = await View();
        Assert.Equal(factory.Clock.GetUtcNow(), DateTimeOffset.Parse((string)view["lastConnectedAt"]!,
            System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(("studio", true), ((string?)view["name"], (bool)view["hasState"]!));
        Assert.Contains(MarkedWorker.Marker, await client.GetStringAsync(PrWatchApp.PrsRoute),
            StringComparison.Ordinal);
        foreach ((string route, string body) in new[]
        {
            (PrWatchApp.ReviewRoute, Tap), (PrWatchApp.MergeRoute, Tap), (PrWatchApp.CancelRoute, Tap),
            (PrWatchApp.SettingsRoute, "{\"enabled\":true}"),
        })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await PostCode(route, body));
        }

        Assert.Equal(0, worker.Taps);
    }

    // --- helpers ---------------------------------------------------------------------------------

    /// <summary>A connection that waits for its proof; <paramref name="from"/>, when given, is its
    /// <c>X-Forwarded-For</c>, as <c>tailscale serve</c> sets it.</summary>
    private Task<WebSocket> OpenAsync(int? number = LinkProtocol.Number, string? from = null)
    {
        return OpenOnAsync(factory, number, from);
    }

    private static async Task<WebSocket> OpenOnAsync(PrWatchFactory on, int? number, string? from)
    {
        WebSocketClient sockets = on.Server.CreateWebSocketClient();
        sockets.ConfigureRequest = request =>
        {
            if (number is { } given)
            {
                request.Headers[LinkProtocol.NumberHeader] = LinkNumber.Text(given);
            }

            if (from is not null)
            {
                request.Headers[RemoteSource.HeaderName] = from;
            }
        };
        return await sockets.ConnectAsync(new Uri("ws://" + Host + RemoteProtocol.Route), CancellationToken.None);
    }

    private async Task<(WebSocket Socket, RemoteNews? News)> ProveAsync(ECDsa with, string name, string purpose,
        string? from = null, PrWatchFactory? on = null)
    {
        WebSocket socket = await OpenOnAsync(on ?? factory, LinkProtocol.Number, from);
        RemoteNews? news = await RemoteDial.ProveAsync(
                socket, address, with, name, LinkProtocol.Number, purpose, CancellationToken.None)
            .WaitAsync(WatcherRig.Bound);
        return (socket, news);
    }

    /// <summary>A connection that waits for its user's answer to <paramref name="code"/>.</summary>
    private async Task<WebSocket> PairAsync(ECDsa with, string name, string code, string? from = null)
    {
        (WebSocket socket, RemoteNews? news) = await ProveAsync(with, name, RemotePurposes.Pair, from);
        Assert.Equal((RemoteStates.Code, code), (news!.State, news.Code));
        return socket;
    }

    /// <summary>An accepted connection that the page server holds.</summary>
    private async Task<WebSocket> WorkAsync(ECDsa with, string name, string? from = null)
    {
        (WebSocket socket, RemoteNews? news) = await ProveAsync(with, name, RemotePurposes.Work, from);
        Assert.Equal(RemoteStates.Accepted, news!.State);
        // The page server says accepted before it shows the worker.
        await WaitForMachine(with, connected: true);
        return socket;
    }

    private static async Task<RemoteNews?> ReplyAsync(WebSocket socket, string code, bool yes)
    {
        await LinkSocket.SendAsync(socket, new RemoteReply { Code = code, Yes = yes }, CancellationToken.None);
        return await RemoteDial.ReadAsync<RemoteNews>(socket, CancellationToken.None).WaitAsync(WatcherRig.Bound);
    }

    private static async Task AssertEnds(WebSocket socket)
    {
        try
        {
            Assert.Null(await RemoteDial.ReadAsync<RemoteNews>(socket, CancellationToken.None)
                .WaitAsync(WatcherRig.Bound));
        }
        catch (Exception exception) when (LinkSocket.IsConnectionEnd(exception))
        {
            // It broke, which is an end too.
        }
    }

    private static async Task AssertRefused(string error, WebSocket socket)
    {
        AssertRefused(error, await RemoteDial.ReadAsync<RemoteNews>(socket, CancellationToken.None)
            .WaitAsync(WatcherRig.Bound));
    }

    private static void AssertRefused(string error, RemoteNews? news)
    {
        Assert.Equal((RemoteStates.Refused, error), (news?.State, news?.Error));
    }

    private async Task AssertUnknownAsync(ECDsa with)
    {
        (WebSocket socket, RemoteNews? news) = await ProveAsync(with, "any", RemotePurposes.Work);
        socket.Dispose();
        AssertRefused(RemoteErrors.UnknownKey, news);
    }

    private async Task<JsonNode> View()
    {
        return JsonNode.Parse(await client.GetStringAsync(PrWatchApp.ConnectionRoute))!;
    }

    private async Task<HttpStatusCode> Code(string route)
    {
        using HttpResponseMessage response = await client.GetAsync(route);
        return response.StatusCode;
    }

    private async Task<HttpStatusCode> PostCode(string route, string body)
    {
        using StringContent content = new(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(route, content);
        return response.StatusCode;
    }
}
