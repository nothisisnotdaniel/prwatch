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

    /// <summary>AC-9.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("0.0.1")]
    [InlineData("")]
    [InlineData(null)]
    public async Task AWorkerOfAnotherVersion_Is409(string? version)
    {
        InvalidOperationException refused =
            await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(version));

        Assert.Contains("409", refused.Message, StringComparison.Ordinal);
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
        Assert.Equal("{\"remote\":false}", await page.GetStringAsync(PrWatchApp.ConnectionRoute));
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
        RemoteDial.SetOptions(worker.Options, "dev");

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
    [InlineData("version")]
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
            wrong == "version" ? "0.0.1" : DevOptions.DevVersion);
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
            waiting.Add(await OpenAsync());
        }

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync());
        Assert.Contains("503", refused.Message, StringComparison.Ordinal);

        waiting[0].Abort();
        WebSocket? next = null;
        await WatcherRig.WaitFor(async () =>
        {
            try
            {
                next = await OpenAsync();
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
                + "\"pairing\":null,\"workers\":[],\"otherVersionAt\":null}",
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

    /// <summary>AC-2, AC-11: one tick before 10 minutes the code still counts, at 10 minutes it doesn't.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ACode_EndsAfter10Minutes()
    {
        using WebSocket socket = await PairAsync(key, "studio", FirstCode);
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

    private async Task<WebSocket> OpenAsync(string? version = DevOptions.DevVersion)
    {
        WebSocketClient sockets = factory.Server.CreateWebSocketClient();
        sockets.ConfigureRequest = request =>
        {
            if (version is not null)
            {
                request.Headers[LinkProtocol.VersionHeader] = version;
            }
        };
        return await sockets.ConnectAsync(new Uri("ws://" + Host + RemoteProtocol.Route), CancellationToken.None);
    }

    private async Task<(WebSocket Socket, RemoteNews? News)> ProveAsync(ECDsa with, string name, string purpose)
    {
        WebSocket socket = await OpenAsync();
        RemoteNews? news = await RemoteDial.ProveAsync(
                socket, address, with, name, DevOptions.DevVersion, purpose, CancellationToken.None)
            .WaitAsync(WatcherRig.Bound);
        return (socket, news);
    }

    /// <summary>A connection that waits for its user's answer to <paramref name="code"/>.</summary>
    private async Task<WebSocket> PairAsync(ECDsa with, string name, string code)
    {
        (WebSocket socket, RemoteNews? news) = await ProveAsync(with, name, RemotePurposes.Pair);
        Assert.Equal((RemoteStates.Code, code), (news!.State, news.Code));
        return socket;
    }

    /// <summary>An accepted connection that the page server holds.</summary>
    private async Task<WebSocket> WorkAsync(ECDsa with, string name)
    {
        (WebSocket socket, RemoteNews? news) = await ProveAsync(with, name, RemotePurposes.Work);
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
