using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using PRWatch.Link;

namespace PRWatch;

/// <summary>The worker's end of the connection: one WebSocket to <c>GET /api/worker</c> of the page server on
/// <c>127.0.0.1</c>, opened again <see cref="RetryDelay"/> after it ended or was refused. The access token is read from
/// its file at each connect and goes only into the request's <c>Authorization</c> header: never into an argument or a
/// log line. With a page address in the data folder (<see cref="RemoteFiles"/>) it connects there instead and only there
/// (<see cref="RemoteDial"/>, without the token), first after <see cref="RetryDelay"/> and then twice as long each time up
/// to <see cref="MaxRetryDelay"/>. The address is read again every <see cref="AddressEvery"/>: a change ends the
/// connection and the wait.</summary>
internal sealed class PageConnection : IDisposable
{
    public const int MaxTokenBytes = 4096;

    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait before the next try with a set address.</summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>With a connect of at most <see cref="ConnectTimeout"/> that a change cancels too, a changed address
    /// counts within 10 s.</summary>
    public static readonly TimeSpan AddressEvery = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait for the page server's answer to a connect.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<IWorkerLink> worker;

    private readonly string tokenFile;

    private readonly Uri address;

    private readonly TimeProvider time;

    private readonly ILogger log;

    private WebSocket? socket;

    /// <summary>Where <see cref="socket"/> leads, or the last try went.</summary>
    private PageTarget target = PageTarget.Loopback;

    private TimeSpan delay = RetryDelay;

    /// <summary>The fixed text for why the last try was refused, when that is known. On one machine only another link
    /// number has one.</summary>
    private string? refusal;

    /// <summary><paramref name="worker"/> is asked for at the first call, after the worker's services have
    /// started.</summary>
    public PageConnection(Func<IWorkerLink> worker, string tokenFile, int port, TimeProvider time, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(tokenFile);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(log);
        this.worker = worker;
        this.tokenFile = tokenFile;
        address = new Uri("ws://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + LinkProtocol.Route);
        this.time = time;
        this.log = log;
    }

    /// <summary>Test-only: the link number that this worker sends, signs and compares; always
    /// <see cref="LinkProtocol.Number"/> in production.</summary>
    internal int Number { get; init; } = LinkProtocol.Number;

    /// <summary>Test-only: opens the connection to the page server at the address, with the token and
    /// <see cref="Number"/>. Always <see cref="OpenAsync"/> in production.</summary>
    internal Func<Uri, string, int, CancellationToken, Task<WebSocket>> Open { get; init; } = OpenAsync;

    /// <summary>The set address and the key; <c>null</c> on Windows and in tests of the connection on one
    /// machine.</summary>
    internal RemoteFiles? Files { get; init; }

    /// <summary>Test-only: opens the connection to a set address; always <see cref="RemoteDial.OpenAsync"/> in
    /// production.</summary>
    internal Func<PageAddress, int, CancellationToken, Task<WebSocket>> OpenRemote { get; init; } =
        (address, number, cancellationToken) => RemoteDial.OpenAsync(address, number, null, cancellationToken);

    /// <summary>Returns once the page server has accepted this worker.</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        string? logged = null;
        while (true)
        {
            socket?.Dispose();
            socket = null;
            PageTarget next = ReadTarget();
            if (next != target)
            {
                target = next;
                delay = RetryDelay;
                logged = null;
            }

            socket = await TryConnectAsync(cancellationToken);
            if (socket is not null)
            {
                delay = RetryDelay;
                return;
            }

            // Once for each reason, not once a try.
            string failure = FailureText();
            if (failure != logged)
            {
                logged = failure;
                log.LogWarning("{Text}", failure);
            }

            await WaitAsync(cancellationToken);
        }
    }

    /// <summary>Answers the page server's calls on the open connection and on every one after it, until
    /// <paramref name="cancellationToken"/> is cancelled.</summary>
    public async Task ServeAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (socket is { } open)
                {
                    // Taken now, for this connection: target changes while a call of it may still be carried out.
                    TapOrigin origin = target.IsSet ? TapOrigin.Remote : TapOrigin.Local;
                    await WithTargetAsync(
                        () => AnswerCallsAsync(open, origin, cancellationToken), open.Abort, cancellationToken);
                    await WaitAsync(cancellationToken);
                }

                await ConnectAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        socket?.Dispose();
    }

    private PageTarget ReadTarget()
    {
        return Files?.ReadTarget() ?? PageTarget.Loopback;
    }

    private string FailureText()
    {
        if (target.IsSet && target.Address is null)
        {
            return "The set page address can't be used, so the worker connects to nothing. "
                + "Run the command 'disconnect', then 'connect' again.";
        }

        string text = target.IsSet
            ? "Can't connect to the page server at the set address. Trying again."
            : "Can't connect to the page server. Trying again every second.";
        return refusal is null ? text : text + " " + refusal;
    }

    /// <summary>Waits before the next try: always <see cref="RetryDelay"/> without a set address. With one, each wait
    /// without a connection in between is twice the last, and a changed address ends it.</summary>
    private async Task WaitAsync(CancellationToken cancellationToken)
    {
        if (!target.IsSet)
        {
            await Task.Delay(RetryDelay, time, cancellationToken);
            return;
        }

        TimeSpan left = delay;
        delay = delay * 2 > MaxRetryDelay ? MaxRetryDelay : delay * 2;
        while (left > TimeSpan.Zero && ReadTarget() == target)
        {
            TimeSpan step = left < AddressEvery ? left : AddressEvery;
            await Task.Delay(step, time, cancellationToken);
            left -= step;
        }
    }

    /// <summary>Runs <paramref name="work"/> and calls <paramref name="changed"/> when the address in the data folder is
    /// no longer the one in use.</summary>
    private async Task WithTargetAsync(Func<Task> work, Action changed, CancellationToken cancellationToken)
    {
        if (Files is null)
        {
            await work();
            return;
        }

        using CancellationTokenSource done = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task watching = WatchTargetAsync(changed, done.Token);
        try
        {
            await work();
        }
        finally
        {
            await done.CancelAsync();
            await watching;
        }
    }

    private async Task WatchTargetAsync(Action changed, CancellationToken done)
    {
        try
        {
            while (ReadTarget() == target)
            {
                await Task.Delay(AddressEvery, time, done);
            }

            changed();
        }
        catch (OperationCanceledException)
        {
            // The work is over.
        }
    }

    private async Task<WebSocket?> TryConnectAsync(CancellationToken cancellationToken)
    {
        refusal = null;
        string? token = target.IsSet ? null : ReadToken();
        if (token is null && target.Address is null)
        {
            return null;
        }

        using CancellationTokenSource timeout = new(ConnectTimeout, time);
        using CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(
            timeout.Token, cancellationToken);
        try
        {
            WebSocket? opened = null;
            await WithTargetAsync(async () => opened = token is not null
                ? await Open(address, token, Number, either.Token)
                : await ConnectRemoteAsync(target, either.Token), either.Cancel, cancellationToken);
            return opened;
        }
        catch (Exception exception) when (LinkSocket.IsConnectionEnd(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            refusal = exception switch
            {
                OtherNumberException other => other.Text,
                PageRefusedException refused when target.IsSet => refused.Text,
                _ => null,
            };
            return null;
        }
    }

    /// <summary>An accepted connection to the set address, or <c>null</c>.</summary>
    private async Task<WebSocket?> ConnectRemoteAsync(PageTarget remote, CancellationToken cancellationToken)
    {
        using ECDsa? key = Files?.ReadKey();
        if (key is null || remote.Address is not { } page)
        {
            refusal = key is null ? RemoteCommands.KeyText : null;
            return null;
        }

        WebSocket next = await OpenRemote(page, Number, cancellationToken);
        bool accepted = false;
        try
        {
            RemoteNews? news = await RemoteDial.ProveAsync(
                next, page, key, remote.Name, Number, RemotePurposes.Work, cancellationToken);
            accepted = news is { State: RemoteStates.Accepted };
            refusal = news is { State: RemoteStates.Refused } ? RemoteCommands.RefusalText(news.Error) : null;
            return accepted ? next : null;
        }
        finally
        {
            if (!accepted)
            {
                next.Dispose();
            }
        }
    }

    /// <summary>The WebSocket to the page server on this machine.</summary>
    internal static async Task<WebSocket> OpenAsync(Uri address, string token, int number,
        CancellationToken cancellationToken)
    {
        ClientWebSocket next = new();
        try
        {
            // Straight to the page server: a proxy would see the token.
            next.Options.Proxy = null;
            next.Options.SetRequestHeader("Authorization", "Bearer " + token);
            next.Options.SetRequestHeader(LinkProtocol.NumberHeader, LinkNumber.Text(number));
            next.Options.CollectHttpResponseDetails = true;
            await next.ConnectAsync(address, cancellationToken);
            return next;
        }
        catch (Exception exception)
        {
            IOException? refused = RemoteDial.Refusal(next, exception, number);
            next.Dispose();
            if (refused is not null)
            {
                throw refused;
            }

            throw;
        }
    }

    /// <summary>The token in the token file, or <c>null</c> for a file that can't be read or holds no token.</summary>
    private string? ReadToken()
    {
        string? text = OperatingSystem.IsWindows()
            ? StoredFile.ReadBytes(tokenFile, MaxTokenBytes) is { } bytes ? Encoding.UTF8.GetString(bytes) : null
            : SafeFileReader.ReadText(tokenFile, MaxTokenBytes);
        string? token = text?.Trim();
        return token is { Length: > 0 } && token.All(character => character is > ' ' and < '\x7f') ? token : null;
    }

    /// <summary>Answers each call in its own task, so a slow one holds up no other, until the connection ends.</summary>
    private async Task AnswerCallsAsync(WebSocket open, TapOrigin origin, CancellationToken cancellationToken)
    {
        // Not disposed: an answer still on its way may use it after the connection ended.
        SemaphoreSlim sending = new(1, 1);
        try
        {
            while (await LinkSocket.ReadAsync<LinkCall>(open, cancellationToken) is { } call)
            {
                _ = Task.Run(
                    () => AnswerAsync(open, call, origin, sending, cancellationToken), CancellationToken.None);
            }
        }
        catch (Exception exception) when (LinkSocket.IsConnectionEnd(exception))
        {
            // The connection ended.
        }
        finally
        {
            open.Abort();
        }
    }

    private async Task AnswerAsync(WebSocket open, LinkCall call, TapOrigin origin, SemaphoreSlim sending,
        CancellationToken cancellationToken)
    {
        LinkAnswer answer;
        try
        {
            answer = await AskWorkerAsync(call, origin);
        }
        catch (Exception)
        {
            // Broad on purpose: one failed call must not end the worker. The page server answers worker_no_answer.
            log.LogError("A call from the page server failed.");
            return;
        }

        try
        {
            await sending.WaitAsync(cancellationToken);
            try
            {
                await LinkSocket.SendAsync(open, answer, cancellationToken);
            }
            finally
            {
                sending.Release();
            }
        }
        catch (Exception exception) when (LinkSocket.IsConnectionEnd(exception))
        {
            // The connection ended: an answer is never sent on another one.
        }
    }

    /// <summary>Hands the call to the worker, a tap or a settings change with where it came from. A link that can't take
    /// that gets it without, which counts as remote.</summary>
    private async Task<LinkAnswer> AskWorkerAsync(LinkCall call, TapOrigin origin)
    {
        IWorkerLink link = worker();
        if (call.Request is { } request)
        {
            RequestAnswer answer = link is ITapLink taps
                ? await taps.SubmitRequestAsync(request, origin)
                : await link.SubmitRequestAsync(request);
            return new LinkAnswer { Id = call.Id, Request = answer };
        }

        if (call.Settings is { } settings)
        {
            SettingsAnswer answer = link is ITapLink changes
                ? await changes.ChangeSettingsAsync(settings, origin)
                : await link.ChangeSettingsAsync(settings);
            return new LinkAnswer { Id = call.Id, Settings = answer };
        }

        if (call.Device is { } device)
        {
            return new LinkAnswer { Id = call.Id, Device = await link.RegisterDeviceAsync(device) };
        }

        return new LinkAnswer { Id = call.Id, State = await link.GetStateAsync() };
    }
}
