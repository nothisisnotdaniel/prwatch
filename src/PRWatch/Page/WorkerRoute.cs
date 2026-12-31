using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using PRWatch.Link;

namespace PRWatch.Page;

/// <summary><c>GET /api/worker</c>, which only the worker on this Mac uses. RoomKit has checked the <c>Host</c> and the
/// access token before it. It answers <c>403 forbidden</c> to a browser (any <c>Origin</c>) and to every <c>Host</c> but
/// <c>127.0.0.1:&lt;port&gt;</c>, so to all that comes through <c>tailscale serve</c>, <c>400 no_websocket</c> to a plain
/// request, <c>400 bad_number</c> or <c>409 other_number</c> to a worker with another link number
/// (<see cref="LinkGate"/>) and <c>409 worker_connected</c> to a second one.</summary>
internal static class WorkerRoute
{
    public const string Forbidden = "forbidden";

    public const string NoWebSocket = "no_websocket";

    public const string Connected = "worker_connected";

    public static void Map(RoomRoutes routes, int port)
    {
        ArgumentNullException.ThrowIfNull(routes);
        string host = "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
        routes.App.UseWebSockets();
        routes.App.MapGet(LinkProtocol.Route, (HttpContext context, LinkGate gate, WorkerConnection connection,
            WaitingTaps waiting, IHostApplicationLifetime lifetime) => Connect(context, gate, connection, waiting,
                host, lifetime.ApplicationStopping));
    }

    private static async Task Connect(HttpContext context, LinkGate gate, WorkerConnection connection,
        WaitingTaps waiting, string host, CancellationToken stopping)
    {
        if (context.Request.Headers.ContainsKey("Origin") || context.Request.Host.Value != host)
        {
            await Refuse(context, StatusCodes.Status403Forbidden, Forbidden);
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            await Refuse(context, StatusCodes.Status400BadRequest, NoWebSocket);
            return;
        }

        if (!await gate.AdmitAsync(context))
        {
            return;
        }

        if (!connection.TryReserve())
        {
            await gate.RefuseConflictAsync(context, Connected);
            return;
        }

        try
        {
            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            using CancellationTokenSource ended = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            Task calls = connection.RunAsync(socket, stopping);
            Task sending = waiting.SendAsync(null, connection, ended.Token);
            try
            {
                await calls;
            }
            finally
            {
                await ended.CancelAsync();
                await sending;
            }
        }
        finally
        {
            connection.Release();
        }
    }

    /// <summary>Answers with <paramref name="status"/> and the fixed <paramref name="code"/>.</summary>
    public static async Task Refuse(HttpContext context, int status, string code)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(new JsonObject { ["error"] = code }.ToJsonString());
    }
}
