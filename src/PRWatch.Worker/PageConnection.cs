using System.Globalization;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using PRWatch.Link;

namespace PRWatch;

/// <summary>The worker's end of the connection: one WebSocket to <c>GET /api/worker</c> of the page server on
/// <c>127.0.0.1</c>, opened again <see cref="RetryDelay"/> after it ended or was refused. The access token is read from
/// its file at each connect and goes only into the request's <c>Authorization</c> header: never into an argument or a
/// log line.</summary>
internal sealed class PageConnection : IDisposable
{
    public const int MaxTokenBytes = 4096;

    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait for the page server's answer to a connect.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<IWorkerLink> worker;

    private readonly string tokenFile;

    private readonly Uri address;

    private readonly string version;

    private readonly TimeProvider time;

    private readonly ILogger log;

    private WebSocket? socket;

    /// <summary><paramref name="worker"/> is asked for at the first call, after the worker's services have
    /// started.</summary>
    public PageConnection(Func<IWorkerLink> worker, string tokenFile, int port, string version, TimeProvider time,
        ILogger log)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(tokenFile);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(log);
        this.worker = worker;
        this.tokenFile = tokenFile;
        address = new Uri("ws://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + LinkProtocol.Route);
        this.version = version;
        this.time = time;
        this.log = log;
    }

    /// <summary>Test-only: opens the connection to the page server at the address, with the token and this worker's
    /// version. Always <see cref="OpenAsync"/> in production.</summary>
    internal Func<Uri, string, string, CancellationToken, Task<WebSocket>> Open { get; init; } = OpenAsync;

    /// <summary>Returns once the page server has accepted this worker.</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        bool logged = false;
        while (true)
        {
            socket?.Dispose();
            socket = await TryConnectAsync(cancellationToken);
            if (socket is not null)
            {
                return;
            }

            if (!logged)
            {
                logged = true;
                log.LogWarning("Can't connect to the page server. Trying again every second.");
            }

            await Task.Delay(RetryDelay, time, cancellationToken);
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
                    await AnswerCallsAsync(open, cancellationToken);
                    await Task.Delay(RetryDelay, time, cancellationToken);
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

    private async Task<WebSocket?> TryConnectAsync(CancellationToken cancellationToken)
    {
        string? token = ReadToken();
        if (token is null)
        {
            return null;
        }

        using CancellationTokenSource timeout = new(ConnectTimeout, time);
        using CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(
            timeout.Token, cancellationToken);
        try
        {
            return await Open(address, token, version, either.Token);
        }
        catch (Exception exception) when (LinkSocket.IsConnectionEnd(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static async Task<WebSocket> OpenAsync(Uri address, string token, string version,
        CancellationToken cancellationToken)
    {
        ClientWebSocket next = new();
        try
        {
            // Straight to the page server: a proxy would see the token.
            next.Options.Proxy = null;
            next.Options.SetRequestHeader("Authorization", "Bearer " + token);
            next.Options.SetRequestHeader(LinkProtocol.VersionHeader, version);
            await next.ConnectAsync(address, cancellationToken);
            return next;
        }
        catch
        {
            next.Dispose();
            throw;
        }
    }

    /// <summary>The token in the token file, or <c>null</c> for a file that can't be read or holds no token.</summary>
    private string? ReadToken()
    {
        string? token = SafeFileReader.ReadText(tokenFile, MaxTokenBytes)?.Trim();
        return token is { Length: > 0 } && token.All(character => character is > ' ' and < '\x7f') ? token : null;
    }

    /// <summary>Answers each call in its own task, so a slow one holds up no other, until the connection ends.</summary>
    private async Task AnswerCallsAsync(WebSocket open, CancellationToken cancellationToken)
    {
        // Not disposed: an answer still on its way may use it after the connection ended.
        SemaphoreSlim sending = new(1, 1);
        try
        {
            while (await LinkSocket.ReadAsync<LinkCall>(open, cancellationToken) is { } call)
            {
                _ = Task.Run(() => AnswerAsync(open, call, sending, cancellationToken), CancellationToken.None);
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

    private async Task AnswerAsync(WebSocket open, LinkCall call, SemaphoreSlim sending,
        CancellationToken cancellationToken)
    {
        LinkAnswer answer;
        try
        {
            answer = await AskWorkerAsync(call);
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

    private async Task<LinkAnswer> AskWorkerAsync(LinkCall call)
    {
        IWorkerLink link = worker();
        if (call.Request is { } request)
        {
            return new LinkAnswer { Id = call.Id, Request = await link.SubmitRequestAsync(request) };
        }

        return call.Settings is { } settings
            ? new LinkAnswer { Id = call.Id, Settings = await link.ChangeSettingsAsync(settings) }
            : new LinkAnswer { Id = call.Id, State = await link.GetStateAsync() };
    }
}
