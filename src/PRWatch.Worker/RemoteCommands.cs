using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using PRWatch.Link;

namespace PRWatch;

/// <summary>The commands that the user runs on the worker's machine: <c>connect</c> pairs this worker with a page server
/// on another machine and then saves its address, <c>confirm</c> lets another worker pair, and <c>disconnect</c> removes
/// the address. Every text is fixed; the name and the code from the page server are shown only in their fixed
/// forms.</summary>
internal sealed class RemoteCommands
{
    public const string Connect = "connect";

    public const string Confirm = "confirm";

    public const string Disconnect = "disconnect";

    public const string Usage =
        "Usage: connect <https address> [--name <name>] [--TokenFile <file>]\n"
        + "       confirm [--TokenFile <file>]\n"
        + "       disconnect [--TokenFile <file>]";

    /// <summary>The answer to every one of the commands on Windows, which reads and writes nothing.</summary>
    public const string NotOnWindowsText =
        "On Windows the worker connects only to the page server on the same PC. Nothing was changed.";

    public const string BadAddressText =
        "The address must be https://<host> or https://<host>:<port>, with nothing after it.";

    public const string BadNameText = "The name must have 1 to 40 of these: A-Z a-z 0-9 . _ - and space.";

    public const string FolderText =
        "PRWatch's data folder can't be used. It must be a real folder of yours that only you can open (mode 0700).";

    public const string KeyText =
        "This worker's key can't be used. Its file must be a regular file of yours that only you can read (mode 0600).";

    public const string NoAnswerText =
        "Can't connect to the page server. Check the address, its certificate and the network.";

    public const string EndedText = "The connection ended before the page server answered. Run the command again.";

    public const string BadMessageText = "The page server sent something unexpected. The command stops here.";

    public const string PageOlderText =
        "The page server's PRWatch is too old for this worker. Update PRWatch on the page server's machine.";

    public const string WorkerOlderText =
        "This worker's PRWatch is too old for the page server. Update PRWatch on this machine.";

    public const string NoRouteText =
        "The page server takes no worker from another machine. Check that it was started with --RemoteWorkers true.";

    public const string WrongHostText =
        "The page server refused this address. It must be the host given with --TailnetHost, with its port.";

    public const string AskText = "Is it the same name and code? [y/N] ";

    public const string DeclinedText = "Declined. Nothing was changed.";

    /// <summary>A no on the new machine is its own cancel, which the page server makes it wait for.</summary>
    public const string ConnectDeclinedText = "Declined. Nothing was changed. This machine can pair again in 1 minute "
        + "at the earliest, or up to 24 hours after several cancels.";

    public const string ShowsOnPageText =
        "Open PRWatch's page and compare. It can take up to 30 seconds until the page shows them.";

    public const string WaitingText =
        "Now run the command 'confirm' on a machine whose worker is paired already.";

    public const string PairedText = "Paired. The worker on this machine now connects to that page server.";

    public const string NotSavedText = "Paired, but the address can't be saved. Run the command again.";

    public const string WantsToPairText = "This worker wants to pair. Compare with the terminal on its machine.";

    public const string ConfirmedText = "Confirmed.";

    public const string NoAddressText = "No page server is set on this machine. Run the command 'connect' first.";

    public const string BadAddressFileText =
        "The saved address can't be used. Run the command 'disconnect', then 'connect' again.";

    public const string DisconnectedText = "The worker on this machine no longer connects to another machine.";

    public const string NotRemovedText = "The address can't be removed. Nothing was changed.";

    private const string NameOption = "--name";

    private const string TokenFileOption = "--TokenFile";

    /// <summary>Stands for the user's own no; only this object does, whatever the page server sends.</summary>
    private static readonly RemoteNews Declined = new() { State = RemoteStates.Refused };

    private static readonly Dictionary<string, string> Refusals = new(StringComparer.Ordinal)
    {
        [RemoteErrors.BadProof] =
            "The page server refused this worker's proof. The address must be the one the page server was started with.",
        [RemoteErrors.UnknownKey] = "The page server doesn't know this worker. Run the command 'connect' again.",
        [RemoteErrors.WorkersUnknown] = "The page server can't read its list of paired workers, so it pairs none.",
        [RemoteErrors.NameTaken] = "Another machine is paired under this name. Choose another name with --name, or remove "
            + "the old machine on the page.",
        [RemoteErrors.TooManyWorkers] =
            "The page server has as many paired machines as it takes. Remove one on the page, then try again.",
        [RemoteErrors.PairingBusy] = "Another pairing is running. Try again when it is done.",
        [RemoteErrors.NoPairing] = "No worker waits for a confirmation.",
        [RemoteErrors.CodeEnded] = "The pairing ended. Start again with the command 'connect'. If the page server says "
            + "another pairing is running, the new machine may have to wait up to 24 hours.",
        [RemoteErrors.CodeExpired] = "The code ran out. The new machine can run 'connect' again in 1 hour.",
        [RemoteErrors.NotSaved] = "The page server couldn't save this worker. Nothing was changed.",
        [RemoteErrors.TooMany] = "The page server is busy. Try again in a moment.",
    };

    /// <summary>The fixed text for the status of a refused connect, or <c>null</c> for any other status.</summary>
    public static string? StatusText(HttpStatusCode status)
    {
        return status switch
        {
            HttpStatusCode.NotFound => NoRouteText,
            HttpStatusCode.Forbidden or HttpStatusCode.MisdirectedRequest => WrongHostText,
            HttpStatusCode.ServiceUnavailable => Refusals[RemoteErrors.TooMany],
            _ => null,
        };
    }

    /// <summary>The fixed text for a refusal's code, or <c>null</c> for a code that isn't known.</summary>
    public static string? RefusalText(string? error)
    {
        return error is not null && Refusals.TryGetValue(error, out string? text) ? text : null;
    }

    private readonly TextReader input;

    private readonly TextWriter output;

    private readonly HostSystem system;

    public RemoteCommands(TextReader input, TextWriter output, HostSystem? system = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        this.input = input;
        this.output = output;
        this.system = system ?? HostSystem.Current;
    }

    /// <summary>Test-only: the link number that the commands send, sign and compare; always
    /// <see cref="LinkProtocol.Number"/> in production.</summary>
    internal int Number { get; init; } = LinkProtocol.Number;

    /// <summary>Test-only: opens the connection; always <see cref="RemoteDial.OpenAsync"/> in production.</summary>
    internal Func<PageAddress, int, CancellationToken, Task<WebSocket>> Open { get; init; } =
        (address, number, cancellationToken) => RemoteDial.OpenAsync(address, number, null, cancellationToken);

    /// <summary>True when <paramref name="args"/> begin with one of the commands.</summary>
    public static bool IsCommand(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Count > 0 && args[0] is Connect or Confirm or Disconnect;
    }

    /// <summary>Runs the command in <paramref name="args"/> and gives the exit code.</summary>
    public async Task<int> RunAsync(IReadOnlyList<string> args, string machineName,
        CancellationToken cancellationToken)
    {
        if (!IsCommand(args) || !TryRead(args, out string? address, out string? name, out string? tokenFile))
        {
            return Say(Usage, DevOptions.RefusedExitCode);
        }

        if (system.IsWindows)
        {
            return Say(NotOnWindowsText, 1);
        }

        RemoteFiles files = new(DataPaths.DataFolder(tokenFile));
        return args[0] switch
        {
            Connect => await ConnectAsync(files, address, name ?? RemoteForms.DefaultName(machineName),
                cancellationToken),
            Confirm => await ConfirmAsync(files, cancellationToken),
            _ => RemoveAddress(files),
        };
    }

    /// <summary>The command's own values; false for anything it doesn't know, or a value given twice.</summary>
    private static bool TryRead(IReadOnlyList<string> args, out string? address, out string? name,
        out string? tokenFile)
    {
        address = null;
        name = null;
        tokenFile = null;
        for (int index = 1; index < args.Count; index++)
        {
            string arg = args[index];
            string? option = new[] { NameOption, TokenFileOption }.FirstOrDefault(known =>
                arg == known || arg.StartsWith(known + "=", StringComparison.Ordinal));
            if (option is null)
            {
                if (arg.StartsWith('-') || address is not null)
                {
                    return false;
                }

                address = arg;
                continue;
            }

            string? value = arg.Length > option.Length ? arg[(option.Length + 1)..]
                : ++index < args.Count ? args[index] : null;
            if (string.IsNullOrWhiteSpace(value) || (option == NameOption ? name : tokenFile) is not null)
            {
                return false;
            }

            if (option == NameOption)
            {
                name = value;
            }
            else
            {
                tokenFile = value;
            }
        }

        return args[0] == Connect ? address is not null : address is null && name is null;
    }

    private async Task<int> ConnectAsync(RemoteFiles files, string? given, string name,
        CancellationToken cancellationToken)
    {
        if (PageAddress.Read(given) is not { } address)
        {
            return Say(BadAddressText, DevOptions.RefusedExitCode);
        }

        if (!RemoteForms.IsName(name))
        {
            return Say(BadNameText, DevOptions.RefusedExitCode);
        }

        if (!files.MakeOrCheckFolder())
        {
            return Say(FolderText, 1);
        }

        using ECDsa? key = files.ReadOrMakeKey();
        if (key is null)
        {
            return Say(KeyText, 1);
        }

        return await TalkAsync(address, key, name, RemotePurposes.Pair, async (socket, first) =>
        {
            if (first is not { State: RemoteStates.Code } || !RemoteForms.IsCode(first.Code))
            {
                return SayRefusal(first);
            }

            await output.WriteLineAsync("Name: " + name);
            await output.WriteLineAsync("Code: " + first.Code);
            await output.WriteLineAsync(ShowsOnPageText);
            RemoteNews? news = await AnswerAsync(socket, first.Code!, cancellationToken);
            if (news is { State: RemoteStates.Waiting })
            {
                await output.WriteLineAsync(WaitingText);
                news = await RemoteDial.ReadAsync<RemoteNews>(socket, cancellationToken);
            }

            if (news is not { State: RemoteStates.Paired })
            {
                return SayRefusal(news, ConnectDeclinedText);
            }

            // Only now: a worker whose pairing failed keeps the page server that it had.
            return files.SaveTarget(address, name) ? Say(PairedText, 0) : Say(NotSavedText, 1);
        }, cancellationToken);
    }

    private async Task<int> ConfirmAsync(RemoteFiles files, CancellationToken cancellationToken)
    {
        PageTarget target = files.ReadTarget();
        if (target.Address is not { } address)
        {
            return Say(target.IsSet ? FolderOrFileText(files) : NoAddressText, 1);
        }

        using ECDsa? key = files.ReadKey();
        if (key is null)
        {
            return Say(KeyText, 1);
        }

        return await TalkAsync(address, key, target.Name, RemotePurposes.Confirm, async (socket, first) =>
        {
            if (first is not { State: RemoteStates.Confirm } || !RemoteForms.IsCode(first.Code)
                || !RemoteForms.IsName(first.Name))
            {
                return SayRefusal(first);
            }

            await output.WriteLineAsync(WantsToPairText);
            await output.WriteLineAsync("Name: " + first.Name);
            await output.WriteLineAsync("Code: " + first.Code);
            RemoteNews? news = await AnswerAsync(socket, first.Code!, cancellationToken);
            return news is { State: RemoteStates.Paired } ? Say(ConfirmedText, 0) : SayRefusal(news);
        }, cancellationToken);
    }

    private int RemoveAddress(RemoteFiles files)
    {
        // Nothing to remove, so the folder doesn't matter.
        return files.ReadTarget() == PageTarget.Loopback || files.RemoveTarget()
            ? Say(DisconnectedText, 0)
            : Say(NotRemovedText, 1);
    }

    /// <summary>Connects, proves the key and hands the first news to <paramref name="talk"/>.</summary>
    private async Task<int> TalkAsync(PageAddress address, ECDsa key, string name, string purpose,
        Func<WebSocket, RemoteNews?, Task<int>> talk, CancellationToken cancellationToken)
    {
        bool opened = false;
        try
        {
            using CancellationTokenSource late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            late.CancelAfter(PageConnection.ConnectTimeout);
            using WebSocket socket = await Open(address, Number, late.Token);
            opened = true;
            RemoteNews? first = await RemoteDial.ProveAsync(socket, address, key, name, Number, purpose, late.Token);
            late.CancelAfter(Timeout.InfiniteTimeSpan);
            return await talk(socket, first);
        }
        catch (OtherNumberException exception)
        {
            return Say(exception.Text, 1);
        }
        catch (PageRefusedException exception)
        {
            return Say(exception.Text, 1);
        }
        catch (Exception exception) when (LinkSocket.IsConnectionEnd(exception))
        {
            return Say(opened ? EndedText : NoAnswerText, 1);
        }
    }

    /// <summary>Asks the user, sends the answer and gives what the page server says then. A pairing that ends while the
    /// question is open ends the command too.</summary>
    private async Task<RemoteNews?> AnswerAsync(WebSocket socket, string code, CancellationToken cancellationToken)
    {
        await output.WriteAsync(AskText);
        await output.FlushAsync(cancellationToken);
        Task<RemoteNews?> news = RemoteDial.ReadAsync<RemoteNews>(socket, cancellationToken);
        // On another thread: a console's read blocks even when it is asked not to.
        Task<string?> answer = Task.Run(input.ReadLine, CancellationToken.None);
        if (await Task.WhenAny(news, answer) == news)
        {
            await output.WriteLineAsync();
            return await news;
        }

        bool yes = await answer is { } line && line.Trim() is "y" or "Y" or "yes";
        await LinkSocket.SendAsync(socket, new RemoteReply { Code = code, Yes = yes }, cancellationToken);
        if (yes)
        {
            return await news;
        }

        // The page server's word isn't waited for: the user said no.
        await LinkSocket.CloseAsync(socket, WebSocketCloseStatus.NormalClosure, cancellationToken);
        _ = news.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return Declined;
    }

    /// <summary>Says why the command ends; <paramref name="declined"/> after the user's own no.</summary>
    private int SayRefusal(RemoteNews? news, string declined = DeclinedText)
    {
        return Say(news switch
        {
            null => EndedText,
            _ when ReferenceEquals(news, Declined) => declined,
            { State: RemoteStates.Refused } when RefusalText(news.Error) is { } text => text,
            _ => BadMessageText,
        }, 1);
    }

    private static string FolderOrFileText(RemoteFiles files)
    {
        return files.MakeOrCheckFolder() ? BadAddressFileText : FolderText;
    }

    private int Say(string text, int exitCode)
    {
        output.WriteLine(text);
        return exitCode;
    }
}
