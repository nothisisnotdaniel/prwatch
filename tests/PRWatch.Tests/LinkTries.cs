using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Primitives;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>What a worker sees of a refusal before the WebSocket opens.</summary>
internal sealed record LinkRefusal(HttpStatusCode Status, string Body, string[] Numbers)
{
    /// <summary>The answer's headers as a <see cref="ClientWebSocket"/> gives them.</summary>
    public IReadOnlyDictionary<string, IEnumerable<string>> Headers => Numbers.Length == 0
        ? new Dictionary<string, IEnumerable<string>>()
        : new Dictionary<string, IEnumerable<string>> { [LinkProtocol.NumberHeader] = Numbers };
}

/// <summary>Connects to the page server in memory as the worker's two dials do. The test server's own WebSocket client
/// says nothing of a refusal but its status, so <see cref="RefusedAsync"/> asks for the whole answer.</summary>
internal static class LinkTries
{
    public const string Loopback = "127.0.0.1:8101";

    /// <summary>Opens a WebSocket with <paramref name="number"/>; a refusal ends as at the real dials
    /// (<see cref="RemoteDial"/>).</summary>
    public static async Task<WebSocket> OpenAsync(TestServer server, string host, string route, int number,
        Action<IHeaderDictionary>? headers = null)
    {
        void Set(IHeaderDictionary all)
        {
            all[LinkProtocol.NumberHeader] = LinkNumber.Text(number);
            headers?.Invoke(all);
        }

        WebSocketClient sockets = server.CreateWebSocketClient();
        sockets.ConfigureRequest = request => Set(request.Headers);
        try
        {
            return await sockets.ConnectAsync(new Uri("ws://" + host + route), CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            LinkRefusal refused = await RefusedAsync(server, host, route, Set);
            throw RemoteDial.Refusal(refused.Status, refused.Headers, number)
                ?? (Exception)new WebSocketException("refused");
        }
    }

    /// <summary>The page server's refusal of a WebSocket request; fails when it accepts the WebSocket.</summary>
    public static async Task<LinkRefusal> RefusedAsync(TestServer server, string host, string route,
        Action<IHeaderDictionary> headers)
    {
        NeverAccepted socket = new();
        HttpContext context = await server.SendAsync(request =>
        {
            request.Request.Method = HttpMethods.Get;
            request.Request.Scheme = "http";
            request.Request.Host = new HostString(host);
            request.Request.Path = route;
            request.Features.Set<IHttpWebSocketFeature>(socket);
            headers(request.Request.Headers);
        });
        using StreamReader reader = new(context.Response.Body);
        string body = await reader.ReadToEndAsync();
        Assert.False(socket.WasAccepted, "The page server accepted the WebSocket.");
        StringValues numbers = context.Response.Headers[LinkProtocol.NumberHeader];
        return new LinkRefusal(
            (HttpStatusCode)context.Response.StatusCode, body, [.. numbers.Select(one => one ?? "")]);
    }

    /// <summary>Stands in for the server's WebSocket support, which leaves one that is there alone.</summary>
    private sealed class NeverAccepted : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;

        public bool WasAccepted { get; private set; }

        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
        {
            WasAccepted = true;
            throw new WebSocketException("not accepted in this test");
        }
    }
}
