using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>The worker's end of a connection to a page server on another machine, with a fake one: where
/// <see cref="PageConnection"/> connects, how long it waits and what a changed address does; and the commands
/// (<see cref="RemoteCommands"/>) with given input and output. The clock is a fake, but not for a command's own
/// connect limit.</summary>
public sealed class RemoteWorkerEndTests : IDisposable
{
    private const string Address = "https://page.tailnet.ts.net";

    private const string Code = "12345678";

    private readonly string folder = RemoteSamples.NewFolder();

    private readonly RemoteFiles files;

    private readonly FakeClock clock = new(FakeClock.DefaultNow);

    private readonly CancellationTokenSource stop = new();

    private readonly Lines log = new();

    /// <summary>Every connect: <c>loopback</c> or the address.</summary>
    private readonly List<string> dialled = [];

    private readonly List<FakeSocket> sockets = [];

    /// <summary>The due times of the timers the worker made since the last connect.</summary>
    private readonly List<TimeSpan> timers = [];

    public RemoteWorkerEndTests()
    {
        files = new RemoteFiles(folder);
        clock.TimerCreating = due =>
        {
            lock (dialled)
            {
                timers.Add(due);
            }
        };
    }

    private string TokenFile => Path.Combine(folder, DataPaths.TokenFileName);

    public void Dispose()
    {
        stop.Dispose();
        RemoteSamples.Delete(folder);
    }

    // --- the running worker ------------------------------------------------------------------------

    /// <summary>AC-13: 1 s doubled up to 30 s, and 1 s again after an accepted connection.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task WithAnAddress_TheWaitDoublesUpTo30Seconds_AndStartsAgainOnceAccepted()
    {
        SetAddress(Address);
        bool accept = false;
        using PageConnection connection = Connection(socket =>
        {
            if (!accept)
            {
                throw new WebSocketException("refused");
            }

            Accept(socket);
        });
        Task connecting = connection.ConnectAsync(stop.Token);
        foreach (int seconds in new[] { 1, 2, 4, 8, 16, 30, 30 })
        {
            await AssertNextDialAfter(seconds);
        }

        accept = true;
        await AssertNextDialAfter(30);
        await connecting.WaitAsync(WatcherRig.Bound);
        accept = false;
        Task serving = connection.ServeAsync(stop.Token);
        // The first timer looks for a changed address while connected; the wait begins with the second.
        await WaitForTimer(0);
        sockets[^1].Break();
        await AssertNextDialAfter(1, first: 1);
        await AssertNextDialAfter(2);

        Assert.All(dialled, address => Assert.Equal(Address, address));
        await StopAsync(serving);
    }

    /// <summary>AC-13.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task WithoutAnAddress_TheWaitIsAlwaysOneSecond()
    {
        WriteToken();
        using PageConnection connection = Connection(_ => throw new WebSocketException("refused"));
        Task connecting = connection.ConnectAsync(stop.Token);

        for (int count = 0; count < 8; count++)
        {
            await AssertNextDialAfter(1);
        }

        Assert.All(dialled, address => Assert.Equal("loopback", address));
        await StopAsync(connecting);
    }

    /// <summary>AC-13: set, changed and removed under a running worker, each within 10 s.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AChangedAddress_TakesEffectInARunningWorker()
    {
        WriteToken();
        using PageConnection connection = Connection(Accept);
        await connection.ConnectAsync(stop.Token);
        Task serving = connection.ServeAsync(stop.Token);

        await AssertDialWithin10Seconds(() => SetAddress(Address));
        await AssertDialWithin10Seconds(() => SetAddress(Address + ":8443"));
        await AssertDialWithin10Seconds(() => Assert.True(files.RemoveTarget()));

        Assert.Equal(["loopback", Address, Address + ":8443", "loopback"], dialled);
        await StopAsync(serving);
    }

    /// <summary>AC-13: also while the worker waits for its next try, however long that is.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AChangedAddress_EndsALongWait()
    {
        SetAddress(Address);
        using PageConnection connection = Connection(_ => throw new WebSocketException("refused"));
        Task connecting = connection.ConnectAsync(stop.Token);
        foreach (int seconds in new[] { 1, 2, 4, 8, 16 })
        {
            await AssertNextDialAfter(seconds);
        }

        await AssertDialWithin10Seconds(() => SetAddress(Address + ":8443"));

        Assert.Equal(Address + ":8443", dialled[^1]);
        await StopAsync(connecting);
    }

    /// <summary>AC-7: an address entry that can't be used, or no key, means no connection at all.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("dangling link")]
    [InlineData("broken")]
    [InlineData("group-readable data folder")]
    [InlineData("no key")]
    public async Task AnUnusableAddressOrKey_ConnectsToNothing(string how)
    {
        WriteToken();
        SetAddress(Address);
        if (how == "no key")
        {
            File.Delete(Path.Combine(folder, RemoteFiles.KeyFileName));
        }
        else
        {
            RemoteSamples.Spoil(folder, RemoteFiles.AddressFileName, how);
        }

        using PageConnection connection = Connection(Accept);
        Task connecting = connection.ConnectAsync(stop.Token);
        for (int count = 0; count < 5; count++)
        {
            await WatcherRig.WaitFor(() => Task.FromResult(clock.HasTimer), "the wait");
            clock.Advance(PageConnection.AddressEvery);
        }

        Assert.Empty(dialled);
        Assert.Single(log.Written);
        await StopAsync(connecting);
    }

    /// <summary>AC-14: the page server's word counts only when it says accepted.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("refused")]
    [InlineData("paired")]
    [InlineData("bad challenge")]
    [InlineData("bad message")]
    public async Task WithoutAnAcceptedProof_NoCallIsAnswered(string answer)
    {
        SetAddress(Address);
        using PageConnection connection = Connection(socket =>
        {
            socket.Say(new RemoteChallenge
            {
                Challenge = answer == "bad challenge" ? "AAAA" : Convert.ToBase64String(new byte[32]),
            });
            if (answer == "bad message")
            {
                socket.SayRaw("{\"state\":1}"u8.ToArray());
            }
            else
            {
                socket.Say(new RemoteNews { State = answer });
            }

            socket.Say(new LinkCall { Id = 1 });
        });
        Task connecting = connection.ConnectAsync(stop.Token);
        await AssertNextDialAfter(1);

        Assert.False(connecting.IsCompleted);
        Assert.Equal(answer == "bad challenge" ? 0 : 1, sockets[0].Untaken);
        await StopAsync(connecting);
    }

    /// <summary>AC-8, AC-15: the proof names the address and holds the public key only, and the log says nothing of
    /// either.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task TheProof_IsForThisAddress_AndNoSecretIsSentOrLogged()
    {
        WriteToken();
        SetAddress(Address);
        using PageConnection connection = Connection(Accept);
        await connection.ConnectAsync(stop.Token);

        RemoteProof proof = await sockets[0].NextSentAsync<RemoteProof>();

        using ECDsa key = files.ReadKey()!;
        Assert.Equal((RemotePurposes.Work, "studio", RemoteKeys.PublicText(key)), (proof.Purpose, proof.Name, proof.Key));
        Assert.True(RemoteKeys.IsSigned(proof.Key, proof.Signature, RemoteKeys.Text(RemotePurposes.Work,
            "page.tailnet.ts.net:443", Convert.ToBase64String(new byte[32]), proof.Key, "studio",
            LinkProtocol.Number)));
        Assert.Empty(log.Written);
    }

    // --- the commands ------------------------------------------------------------------------------

    /// <summary>AC-1, AC-15: the address counts only after the pairing.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task Connect_ShowsTheNameAndCode_AndSavesTheAddressOnceItIsPaired()
    {
        FakeSocket socket = Challenge();
        socket.Say(new RemoteNews { State = RemoteStates.Code, Code = Code });
        StringWriter output = new();
        Task<int> running = Command("y\n", output, socket, "connect", Address, "--name", "studio");
        RemoteProof proof = await socket.NextSentAsync<RemoteProof>();
        RemoteReply reply = await socket.NextSentAsync<RemoteReply>();
        Assert.Same(PageTarget.Loopback, files.ReadTarget());
        socket.Say(new RemoteNews { State = RemoteStates.Waiting });
        socket.Say(new RemoteNews { State = RemoteStates.Paired });

        Assert.Equal(0, await running.WaitAsync(WatcherRig.Bound));

        Assert.Equal((RemotePurposes.Pair, "studio"), (proof.Purpose, proof.Name));
        Assert.Equal((Code, true), (reply.Code, reply.Yes));
        Assert.Equal(PageTarget.To(PageAddress.Read(Address)!, "studio"), files.ReadTarget());
        AssertLines(output, "Name: studio", "Code: " + Code, RemoteCommands.ShowsOnPageText,
            RemoteCommands.AskText + RemoteCommands.WaitingText, RemoteCommands.PairedText);
        Assert.Contains("30 seconds", RemoteCommands.ShowsOnPageText, StringComparison.Ordinal);
    }

    /// <summary>Everything but a yes is a no.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("n\n")]
    [InlineData("\n")]
    [InlineData("")]
    [InlineData("yy\n")]
    public async Task Connect_WithoutAYes_SavesNothing(string input)
    {
        FakeSocket socket = Challenge();
        socket.Say(new RemoteNews { State = RemoteStates.Code, Code = Code });
        StringWriter output = new();

        Assert.Equal(1, await Command(input, output, socket, "connect", Address).WaitAsync(WatcherRig.Bound));

        await socket.NextSentAsync<RemoteProof>();
        Assert.False((await socket.NextSentAsync<RemoteReply>()).Yes);
        // Job 1183: the new machine's no is its own cancel, which the page server makes it wait for.
        Assert.EndsWith("Declined. Nothing was changed. This machine can pair again in 1 minute at the earliest, or up "
            + "to 24 hours after several cancels." + Environment.NewLine, output.ToString(), StringComparison.Ordinal);
        Assert.Same(PageTarget.Loopback, files.ReadTarget());
    }

    /// <summary>AC-14: a name or code in another form ends the command and is not printed.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("connect", "1234567", null)]
    [InlineData("connect", "1234567\u001b", null)]
    [InlineData("connect", null, null)]
    [InlineData("confirm", "MARK5678", "laptop")]
    [InlineData("confirm", Code, "MARK\u001b[2J")]
    [InlineData("confirm", Code, "")]
    [InlineData("confirm", Code, null)]
    [InlineData("confirm", Code, "MARKMARKMARKMARKMARKMARKMARKMARKMARKMARKM")]
    public async Task ANameOrCodeInAnotherForm_EndsTheCommandUnprinted(string command, string? code, string? name)
    {
        SetAddress(Address);
        FakeSocket socket = Challenge();
        socket.Say(new RemoteNews
        {
            State = command == "connect" ? RemoteStates.Code : RemoteStates.Confirm,
            Code = code,
            Name = name,
        });
        StringWriter output = new();
        string[] args = command == "connect" ? [command, Address] : [command];

        Assert.Equal(1, await Command("y\n", output, socket, args).WaitAsync(WatcherRig.Bound));

        Assert.Equal(RemoteCommands.BadMessageText + Environment.NewLine, output.ToString());
        await socket.NextSentAsync<RemoteProof>();
        Assert.Equal(0, socket.Untaken);
    }

    /// <summary>AC-14: the page server's reasons are shown as fixed texts, an unknown one not at all.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ARefusal_IsAFixedText()
    {
        List<string> texts = [];
        foreach (string error in RemoteErrors.All.Append("MARK"))
        {
            FakeSocket socket = Challenge();
            socket.Say(new RemoteNews { State = RemoteStates.Refused, Error = error });
            StringWriter output = new();
            Assert.Equal(1, await Command("", output, socket, "connect", Address).WaitAsync(WatcherRig.Bound));
            texts.Add(output.ToString().Trim());
        }

        Assert.Equal(texts.Count, texts.Distinct().Count());
        Assert.Equal(RemoteCommands.BadMessageText, texts[^1]);
        // Job 1090, AC-12 and AC-13: these two say what to do.
        Assert.Contains("Another machine is paired under this name. Choose another name with --name, or remove the old "
            + "machine on the page.", texts);
        Assert.Contains("The page server has as many paired machines as it takes. Remove one on the page, then try again.",
            texts);
        Assert.Same(PageTarget.Loopback, files.ReadTarget());
    }

    /// <summary>AC-11: a code that ends while the question is open ends the command, with no answer given.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ACodeThatEnds_EndsTheOpenQuestion()
    {
        FakeSocket socket = Challenge();
        socket.Say(new RemoteNews { State = RemoteStates.Code, Code = Code });
        socket.Say(new RemoteNews { State = RemoteStates.Refused, Error = RemoteErrors.CodeExpired });
        using BlockedReader input = new();
        StringWriter output = new();

        int code = await new RemoteCommands(input, output) { Open = (_, _, _) => Task.FromResult<WebSocket>(socket) }
            .RunAsync(["connect", Address, "--TokenFile", TokenFile], "studio", stop.Token).WaitAsync(WatcherRig.Bound);

        Assert.Equal(1, code);
        Assert.Contains("The code ran out. The new machine can run 'connect' again in 1 hour.", output.ToString(),
            StringComparison.Ordinal);
    }

    /// <summary>Job 1183, AC-12: <c>code_ended</c> warns of the wait, in <c>connect</c> and in
    /// <c>confirm</c>.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("connect")]
    [InlineData("confirm")]
    public async Task ACodeThatWasEnded_WarnsOfTheWait(string command)
    {
        SetAddress(Address);
        FakeSocket socket = Challenge();
        socket.Say(command == "connect"
            ? new RemoteNews { State = RemoteStates.Code, Code = Code }
            : new RemoteNews { State = RemoteStates.Confirm, Code = Code, Name = "laptop" });
        StringWriter output = new();
        string[] args = command == "connect" ? [command, Address] : [command];
        Task<int> running = Command("y\n", output, socket, args);
        await socket.NextSentAsync<RemoteProof>();
        Assert.True((await socket.NextSentAsync<RemoteReply>()).Yes);
        socket.Say(new RemoteNews { State = RemoteStates.Refused, Error = RemoteErrors.CodeEnded });

        Assert.Equal(1, await running.WaitAsync(WatcherRig.Bound));

        Assert.EndsWith("The pairing ended. Start again with the command 'connect'. If the page server says another "
            + "pairing is running, the new machine may have to wait up to 24 hours." + Environment.NewLine,
            output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Job 1183, AC-12: a no on a paired machine says nothing about a wait, which it doesn't get.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task Confirm_WithANo_SaysNothingAboutAWait()
    {
        SetAddress(Address);
        FakeSocket socket = Challenge();
        socket.Say(new RemoteNews { State = RemoteStates.Confirm, Code = Code, Name = "laptop" });
        StringWriter output = new();
        Task<int> running = Command("n\n", output, socket, "confirm");
        await socket.NextSentAsync<RemoteProof>();
        Assert.False((await socket.NextSentAsync<RemoteReply>()).Yes);

        Assert.Equal(1, await running.WaitAsync(WatcherRig.Bound));

        Assert.EndsWith(RemoteCommands.AskText + "Declined. Nothing was changed." + Environment.NewLine,
            output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("pair again", output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>AC-3: <c>confirm</c> shows the other worker's name and code and sends the answer for it.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task Confirm_ShowsTheOtherWorker_AndConfirmsIt()
    {
        SetAddress(Address);
        FakeSocket socket = Challenge();
        socket.Say(new RemoteNews { State = RemoteStates.Confirm, Code = Code, Name = "laptop" });
        StringWriter output = new();
        Task<int> running = Command("y\n", output, socket, "confirm");
        Assert.Equal(RemotePurposes.Confirm, (await socket.NextSentAsync<RemoteProof>()).Purpose);
        Assert.Equal((Code, true), (await socket.NextSentAsync<RemoteReply>()) is { } reply ? (reply.Code, reply.Yes)
            : default);
        socket.Say(new RemoteNews { State = RemoteStates.Paired });

        Assert.Equal(0, await running.WaitAsync(WatcherRig.Bound));

        AssertLines(output, RemoteCommands.WantsToPairText, "Name: laptop", "Code: " + Code,
            RemoteCommands.AskText + RemoteCommands.ConfirmedText);
    }

    [NotWindowsFact(SkipReasons.Remote)]
    public async Task Disconnect_RemovesTheAddress_AndKeepsTheKey()
    {
        SetAddress(Address);
        StringWriter output = new();

        Assert.Equal(0, await Command("", output, new FakeSocket(), "disconnect"));
        Assert.Equal(0, await Command("", output, new FakeSocket(), "disconnect"));
        Assert.Equal(1, await Command("", output, new FakeSocket(), "confirm"));

        Assert.Same(PageTarget.Loopback, files.ReadTarget());
        using ECDsa? key = files.ReadKey();
        Assert.NotNull(key);
        AssertLines(output, RemoteCommands.DisconnectedText, RemoteCommands.DisconnectedText,
            RemoteCommands.NoAddressText);
    }

    /// <summary>AC-7, AC-8: refused before any connection.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(2, RemoteCommands.Usage, "connect")]
    [InlineData(2, RemoteCommands.Usage, "connect", Address, "more")]
    [InlineData(2, RemoteCommands.Usage, "connect", Address, "--other")]
    [InlineData(2, RemoteCommands.Usage, "connect", Address, "--name")]
    [InlineData(2, RemoteCommands.Usage, "connect", Address, "--name=a", "--name=b")]
    [InlineData(2, RemoteCommands.Usage, "confirm", Address)]
    [InlineData(2, RemoteCommands.Usage, "disconnect", "--name", "a")]
    [InlineData(2, RemoteCommands.BadAddressText, "connect", "http://page.tailnet.ts.net")]
    [InlineData(2, RemoteCommands.BadAddressText, "connect", Address + "/path")]
    [InlineData(2, RemoteCommands.BadNameText, "connect", Address, "--name", "<b>")]
    public async Task ABadCommandLine_IsRefused(int exitCode, string text, params string[] args)
    {
        StringWriter output = new();

        Assert.Equal(exitCode, await Command("", output, socket: null, args));

        Assert.Equal(text + Environment.NewLine, output.ToString());
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    /// <summary>AC-8.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("group-readable data folder", RemoteCommands.FolderText)]
    [InlineData("linked data folder", RemoteCommands.FolderText)]
    [InlineData("link", RemoteCommands.KeyText)]
    [InlineData("wrong mode", RemoteCommands.KeyText)]
    public async Task Connect_WithABadFolderOrKey_IsRefused(string how, string text)
    {
        files.ReadOrMakeKey()!.Dispose();
        RemoteSamples.Spoil(folder, RemoteFiles.KeyFileName, how);
        StringWriter output = new();

        Assert.Equal(1, await Command("", output, socket: null, "connect", Address));

        Assert.Equal(text + Environment.NewLine, output.ToString());
    }

    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("connect", false)]
    [InlineData("connect", true)]
    [InlineData("confirm", true)]
    public async Task APageServerThatDoesntConnect_IsAFixedText(string command, bool saved)
    {
        await AssertCommandFails(command, saved, _ => null, LinkProtocol.Number, RemoteCommands.NoAnswerText);
    }

    /// <summary>Job 1140, AC-11 and AC-12: another link number names the side to update; the worker's own number and
    /// one that isn't valid name none. Nothing of an earlier setup changes.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("connect", false, "1", RemoteCommands.PageOlderText)]
    [InlineData("connect", true, "1", RemoteCommands.PageOlderText)]
    [InlineData("connect", true, null, RemoteCommands.PageOlderText)]
    [InlineData("connect", false, "3", RemoteCommands.WorkerOlderText)]
    [InlineData("confirm", true, "1", RemoteCommands.PageOlderText)]
    [InlineData("confirm", true, "3", RemoteCommands.WorkerOlderText)]
    [InlineData("connect", true, "2", RemoteCommands.NoAnswerText)]
    [InlineData("confirm", true, "<b>MARK", RemoteCommands.NoAnswerText)]
    public async Task ACommandAtAPageServerWithAnotherNumber_SaysWhichSideToUpdate(string command, bool saved,
        string? page, string text)
    {
        await AssertCommandFails(command, saved, number => Conflict(page, number), number: 2, text);
    }

    /// <summary>Job 1140, AC-11 and AC-12: with a set address and on one machine, once for each reason, at the usual
    /// waits, and connected without a restart once the page server fits.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWorkerWithAnotherNumber_LogsWhichSideToUpdate_AndConnectsOnceThePageFits(bool remote)
    {
        if (remote)
        {
            SetAddress(Address);
        }
        else
        {
            WriteToken();
        }

        string? page = "1";
        using PageConnection connection = Connection(socket =>
        {
            if (page != "fits")
            {
                throw Conflict(page, 2) ?? (Exception)new WebSocketException("MARK");
            }

            if (remote)
            {
                Accept(socket);
            }
        }, number: 2);
        Task connecting = connection.ConnectAsync(stop.Token);
        int wait = 1;
        foreach (string? answer in new[] { "1", null, "3", "3", "2", "<b>MARK", "fits" })
        {
            // The first connect is over once its text is there; each later one is over once the worker waits again.
            await WaitForTimer(0);
            page = answer;
            await AssertNextDialAfter(wait);
            wait = remote ? Math.Min(wait * 2, 30) : 1;
        }

        await connecting.WaitAsync(WatcherRig.Bound);
        string general = remote
            ? "Can't connect to the page server at the set address. Trying again."
            : "Can't connect to the page server. Trying again every second.";
        Assert.Equal(
            [general + " " + RemoteCommands.PageOlderText, general + " " + RemoteCommands.WorkerOlderText, general],
            log.Written);
    }

    /// <summary>Job 1140, AC-7, AC-11 and AC-12: the shared reading of a refusal.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(HttpStatusCode.Conflict, RemoteCommands.PageOlderText)]
    [InlineData(HttpStatusCode.Conflict, RemoteCommands.PageOlderText, "1")]
    [InlineData(HttpStatusCode.Conflict, RemoteCommands.WorkerOlderText, "3")]
    [InlineData(HttpStatusCode.Conflict, RemoteCommands.WorkerOlderText, "999999999")]
    [InlineData(HttpStatusCode.Conflict, null, "2")]
    [InlineData(HttpStatusCode.Conflict, null, "0")]
    [InlineData(HttpStatusCode.Conflict, null, "01")]
    [InlineData(HttpStatusCode.Conflict, null, "+1")]
    [InlineData(HttpStatusCode.Conflict, null, "1.0")]
    [InlineData(HttpStatusCode.Conflict, null, "1000000000")]
    [InlineData(HttpStatusCode.Conflict, null, "")]
    [InlineData(HttpStatusCode.Conflict, null, "1", "1")]
    [InlineData(HttpStatusCode.BadRequest, null, "1")]
    [InlineData(HttpStatusCode.InternalServerError, null)]
    [InlineData(HttpStatusCode.NotFound, RemoteCommands.NoRouteText, "1")]
    public void ARefusal_IsReadByItsStatusAndNumber(HttpStatusCode status, string? text, params string[] numbers)
    {
        Dictionary<string, IEnumerable<string>> headers = numbers.Length == 0
            ? [] : new() { [LinkProtocol.NumberHeader] = numbers };

        IOException? refusal = RemoteDial.Refusal(status, headers, number: 2);

        Assert.Equal(text, refusal switch
        {
            OtherNumberException other => other.Text,
            PageRefusedException refused => refused.Text,
            _ => null,
        });
        Assert.Equal(status == HttpStatusCode.Conflict && text is not null, refusal is OtherNumberException);
    }

    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(HttpStatusCode.NotFound, RemoteCommands.NoRouteText)]
    [InlineData(HttpStatusCode.Forbidden, RemoteCommands.WrongHostText)]
    [InlineData(HttpStatusCode.MisdirectedRequest, RemoteCommands.WrongHostText)]
    public async Task ARefusedConnect_SaysWhy_ByItsStatus(HttpStatusCode status, string text)
    {
        StringWriter output = new();
        RemoteCommands commands = new(new StringReader(""), output)
        {
            Open = (_, _, _) => throw new PageRefusedException(RemoteCommands.StatusText(status)!),
        };

        Assert.Equal(1, await commands.RunAsync(["connect", Address, "--TokenFile=" + TokenFile], "", stop.Token));

        Assert.Equal(text + Environment.NewLine, output.ToString());
    }

    [NotWindowsFact(SkipReasons.Remote)]
    public void OnlyTheThreeWords_AreCommands()
    {
        Assert.All(new[] { "connect", "confirm", "disconnect" }, word => Assert.True(RemoteCommands.IsCommand([word])));
        Assert.False(RemoteCommands.IsCommand([]));
        Assert.False(RemoteCommands.IsCommand(["version"]));
        Assert.False(RemoteCommands.IsCommand(["--TokenFile=x", "connect"]));
    }

    // --- helpers -----------------------------------------------------------------------------------

    /// <summary>What a worker with <paramref name="number"/> makes of a <c>409</c> with <paramref name="page"/> in its
    /// header, or without the header.</summary>
    private static IOException? Conflict(string? page, int number)
    {
        Dictionary<string, IEnumerable<string>> headers = page is null
            ? [] : new() { [LinkProtocol.NumberHeader] = [page] };
        return RemoteDial.Refusal(HttpStatusCode.Conflict, headers, number);
    }

    /// <summary>The command ends with 1 and prints only <paramref name="text"/>. In an empty folder only the key is
    /// new; with a <paramref name="saved"/> address no file changes.</summary>
    private async Task AssertCommandFails(string command, bool saved, Func<int, IOException?> refuse, int number,
        string text)
    {
        if (saved)
        {
            SetAddress("https://earlier.tailnet.ts.net");
        }

        string before = FilesText();
        StringWriter output = new();
        RemoteCommands commands = new(new StringReader(""), output)
        {
            Number = number,
            Open = (_, sent, _) =>
            {
                Assert.Equal(number, sent);
                throw refuse(sent) ?? (Exception)new WebSocketException("MARK");
            },
        };
        string[] args = command == "connect" ? [command, Address] : [command];

        Assert.Equal(1, await commands.RunAsync([.. args, "--TokenFile=" + TokenFile], "studio", stop.Token));

        Assert.Equal(text + Environment.NewLine, output.ToString());
        if (saved)
        {
            Assert.Equal(before, FilesText());
        }
        else
        {
            Assert.Equal([RemoteFiles.KeyFileName],
                Directory.GetFileSystemEntries(folder).Select(Path.GetFileName));
            Assert.Same(PageTarget.Loopback, files.ReadTarget());
        }
    }

    /// <summary>Every file of the data folder with its bytes.</summary>
    private string FilesText()
    {
        return string.Join('\n', Directory.GetFiles(folder).Order(StringComparer.Ordinal)
            .Select(file => file + " " + Convert.ToHexString(File.ReadAllBytes(file))));
    }

    private PageConnection Connection(Action<FakeSocket> onDial, int number = LinkProtocol.Number)
    {
        return new PageConnection(() => new MarkedWorker(), TokenFile, DevOptions.DefaultPort, clock, log)
        {
            Number = number,
            Files = files,
            Open = (_, _, _, _) => DialAsync("loopback", onDial),
            OpenRemote = (address, _, _) => DialAsync(address.Text, onDial),
        };
    }

    private async Task<WebSocket> DialAsync(string address, Action<FakeSocket> onDial)
    {
        await Task.Yield();
        FakeSocket socket = new();
        lock (dialled)
        {
            sockets.Add(socket);
            dialled.Add(address);
            timers.Clear();
        }

        if (address != "loopback" || onDial != Accept)
        {
            onDial(socket);
        }

        return socket;
    }

    private static void Accept(FakeSocket socket)
    {
        socket.Say(new RemoteChallenge { Challenge = Convert.ToBase64String(new byte[32]) });
        socket.Say(new RemoteNews { State = RemoteStates.Accepted });
    }

    private static FakeSocket Challenge()
    {
        FakeSocket socket = new();
        socket.Say(new RemoteChallenge { Challenge = Convert.ToBase64String(new byte[32]) });
        return socket;
    }

    private int Dialled()
    {
        lock (dialled)
        {
            return dialled.Count;
        }
    }

    private TimeSpan? Timer(int index)
    {
        lock (dialled)
        {
            return index < timers.Count ? timers[index] : null;
        }
    }

    /// <summary>Waits until the worker has armed its timer number <paramref name="index"/> since the last connect. The
    /// connect's own timers were made before it and are gone by then, so that timer is the only one.</summary>
    private Task WaitForTimer(int index)
    {
        return WatcherRig.WaitFor(() => Task.FromResult(Timer(index) is not null && clock.HasTimer), "the timer");
    }

    /// <summary>The next connect comes after exactly these seconds of the fake clock, waited in steps of at most
    /// <see cref="PageConnection.AddressEvery"/>. <paramref name="first"/> is the first timer of that wait.</summary>
    private async Task AssertNextDialAfter(int seconds, int first = 0)
    {
        await WatcherRig.WaitFor(() => Task.FromResult(Dialled() > 0), "the first connect");
        int before = Dialled();
        TimeSpan left = TimeSpan.FromSeconds(seconds);
        for (int index = first; left > TimeSpan.Zero; index++)
        {
            await WaitForTimer(index);
            TimeSpan step = left < PageConnection.AddressEvery ? left : PageConnection.AddressEvery;
            Assert.Equal(step, Timer(index));
            Assert.Equal(before, Dialled());
            clock.Advance(step);
            left -= step;
        }

        await WatcherRig.WaitFor(() => Task.FromResult(Dialled() == before + 1), "the next connect");
    }

    /// <summary>Changes the address while the worker waits on its timer and moves the clock from timer to timer until it
    /// connects, which must take no more than 10 s.</summary>
    private async Task AssertDialWithin10Seconds(Action change)
    {
        await WaitForTimer(0);
        int count = Dialled() + 1;
        change();
        TimeSpan waited = TimeSpan.Zero;
        for (int index = Timers() - 1; Dialled() < count; index++)
        {
            await WatcherRig.WaitFor(
                () => Task.FromResult(Dialled() == count || (Timer(index) is not null && clock.HasTimer)), "a timer");
            // A connect begins with its time limit: nothing is left to wait for but the connect.
            if (Dialled() == count || Timer(index) == PageConnection.ConnectTimeout)
            {
                break;
            }

            TimeSpan step = Timer(index)!.Value;
            waited += step;
            clock.Advance(step);
        }

        await WatcherRig.WaitFor(() => Task.FromResult(Dialled() == count), "the connect to the changed address");
        Assert.InRange(waited, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    private int Timers()
    {
        lock (dialled)
        {
            return timers.Count;
        }
    }

    private async Task StopAsync(Task running)
    {
        await stop.CancelAsync();
        try
        {
            await running.WaitAsync(WatcherRig.Bound);
        }
        catch (OperationCanceledException)
        {
            // ConnectAsync ends that way.
        }
    }

    private void SetAddress(string address)
    {
        files.ReadOrMakeKey()!.Dispose();
        Assert.True(files.SaveTarget(PageAddress.Read(address)!, "studio"));
    }

    private void WriteToken()
    {
        File.WriteAllText(TokenFile, "abc\n");
        RemoteSamples.SetMode(TokenFile, 384);
    }

    /// <summary>Runs a command on this test's data folder. Without a <paramref name="socket"/> a connect fails the
    /// test.</summary>
    private Task<int> Command(string input, StringWriter output, FakeSocket? socket, params string[] args)
    {
        RemoteCommands commands = new(new StringReader(input), output)
        {
            Open = (_, _, _) => Task.FromResult<WebSocket>(socket ?? throw new InvalidDataException("connected")),
        };
        return commands.RunAsync([args[0], "--TokenFile=" + TokenFile, .. args[1..]], "studio", stop.Token);
    }

    private static void AssertLines(StringWriter output, params string[] lines)
    {
        Assert.Equal(string.Join(Environment.NewLine, lines) + Environment.NewLine, output.ToString());
    }

    /// <summary>A terminal at which nobody types; a read ends with the test.</summary>
    private sealed class BlockedReader : TextReader
    {
        private readonly ManualResetEventSlim ended = new();

        public override string? ReadLine()
        {
            ended.Wait();
            return null;
        }

        protected override void Dispose(bool disposing)
        {
            ended.Set();
            base.Dispose(disposing);
        }
    }

    private sealed class Lines : ILogger
    {
        private readonly List<string> written = [];

        public IReadOnlyList<string> Written
        {
            get
            {
                lock (written)
                {
                    return [.. written];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (written)
            {
                written.Add(formatter(state, exception) + exception);
            }
        }
    }
}
