using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using PRWatch.Link;

namespace PRWatch;

/// <summary>The page server has another link number (<see cref="LinkProtocol.Number"/>), so the connection wasn't
/// opened.</summary>
internal sealed class OtherNumberException : IOException
{
    public OtherNumberException(string text)
    {
        Text = text;
    }

    /// <summary>The fixed text for the side that is too old; nothing the page server sent.</summary>
    public string Text { get; }
}

/// <summary>The page server answered the request with a status that says why, so the connection wasn't
/// opened.</summary>
internal sealed class PageRefusedException : IOException
{
    public PageRefusedException(string text)
    {
        Text = text;
    }

    /// <summary>The fixed text for the status; nothing the page server sent.</summary>
    public string Text { get; }
}

/// <summary>Opens the worker's connection to a page server on another machine and proves this worker's key. The
/// connection is TLS with .NET's own check of the certificate and its name, straight to the address: no proxy, no
/// redirect, no cookie, and never the page's access token.</summary>
internal static class RemoteDial
{
    /// <summary>The WebSocket to <paramref name="address"/>. <paramref name="testOnly"/> is for the tests, which add
    /// their own certificate authority and dial a local port; always <c>null</c> in production.</summary>
    public static async Task<WebSocket> OpenAsync(PageAddress address, int number,
        Action<SocketsHttpHandler>? testOnly, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        // Disposed after the connect, as ClientWebSocket does with its own: an open WebSocket has left it.
        using SocketsHttpHandler handler = new()
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
        };
        testOnly?.Invoke(handler);
        ClientWebSocket next = new();
        try
        {
            using HttpMessageInvoker invoker = new(handler);
            SetOptions(next.Options, number);
            await next.ConnectAsync(address.Socket, invoker, cancellationToken);
            return next;
        }
        catch (Exception exception)
        {
            IOException? refusal = Refusal(next, exception, number);
            next.Dispose();
            if (refusal is not null)
            {
                throw refusal;
            }

            throw;
        }
    }

    /// <summary>What a failed connect of <paramref name="socket"/>, not disposed yet, means by the page server's
    /// answer; <c>null</c> when it says nothing more than <paramref name="exception"/>.</summary>
    public static IOException? Refusal(ClientWebSocket socket, Exception exception, int number)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return exception is WebSocketException
            ? Refusal(socket.HttpStatusCode, socket.HttpResponseHeaders, number)
            : null;
    }

    /// <summary>The same by the answer's status and headers, for a worker with the link number
    /// <paramref name="number"/>.</summary>
    public static IOException? Refusal(HttpStatusCode status,
        IReadOnlyDictionary<string, IEnumerable<string>>? headers, int number)
    {
        if (status != HttpStatusCode.Conflict)
        {
            return RemoteCommands.StatusText(status) is { } text ? new PageRefusedException(text) : null;
        }

        string[] values = headers is not null
            && headers.TryGetValue(LinkProtocol.NumberHeader, out IEnumerable<string>? given) ? [.. given] : [];
        return LinkNumber.OfPage(values, number) switch
        {
            LinkFit.PageOlder => new OtherNumberException(RemoteCommands.PageOlderText),
            LinkFit.WorkerOlder => new OtherNumberException(RemoteCommands.WorkerOlderText),
            _ => null,
        };
    }

    /// <summary>This worker's link number, how this end notices a dead connection, and that the answer to a
    /// refused request is kept.</summary>
    public static void SetOptions(ClientWebSocketOptions options, int number)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.KeepAliveInterval = RemoteProtocol.PingInterval;
        options.KeepAliveTimeout = RemoteProtocol.PingTimeout;
        options.CollectHttpResponseDetails = true;
        options.SetRequestHeader(LinkProtocol.NumberHeader, LinkNumber.Text(number));
    }

    /// <summary>Answers the page server's challenge on <paramref name="socket"/> for one purpose
    /// (<see cref="RemotePurposes"/>) and gives what it says then, or <c>null</c> when the connection ended.</summary>
    public static async Task<RemoteNews?> ProveAsync(WebSocket socket, PageAddress address, ECDsa key, string name,
        int number, string purpose, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (await ReadAsync<RemoteChallenge>(socket, cancellationToken) is not { } challenge
            || !IsChallenge(challenge.Challenge))
        {
            return null;
        }

        string publicKey = RemoteKeys.PublicText(key);
        byte[] text = RemoteKeys.Text(purpose, address.Signed, challenge.Challenge, publicKey, name, number);
        await LinkSocket.SendAsync(socket, new RemoteProof
        {
            Purpose = purpose,
            Key = publicKey,
            Name = name,
            Signature = RemoteKeys.Sign(key, text),
        }, cancellationToken);
        return await ReadAsync<RemoteNews>(socket, cancellationToken);
    }

    /// <summary>The next message of the handshake or a pairing.</summary>
    public static Task<T?> ReadAsync<T>(WebSocket socket, CancellationToken cancellationToken)
        where T : class
    {
        return LinkSocket.ReadAsync<T>(socket, cancellationToken, RemoteProtocol.MaxMessageBytes);
    }

    private static bool IsChallenge(string challenge)
    {
        byte[] bytes = new byte[RemoteProtocol.ChallengeBytes];
        return Convert.TryFromBase64String(challenge, bytes, out int length)
            && length == RemoteProtocol.ChallengeBytes
            && Convert.ToBase64String(bytes) == challenge;
    }
}
