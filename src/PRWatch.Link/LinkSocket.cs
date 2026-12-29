using System.Net.WebSockets;
using System.Text.Json;

namespace PRWatch.Link;

/// <summary>Sends and reads one <see cref="LinkJson"/> message per WebSocket text message, the same on both
/// ends.</summary>
internal static class LinkSocket
{
    private const int ChunkBytes = 16 * 1024;

    /// <summary>Sends <paramref name="message"/>. Only one send at a time per socket.</summary>
    public static Task SendAsync<T>(WebSocket socket, T message, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(socket);
        return socket.SendAsync(LinkJson.Write(message), WebSocketMessageType.Text, endOfMessage: true,
            cancellationToken);
    }

    /// <summary>The next message, or <c>null</c> when the connection is over: the other end closed it, or it sent a
    /// message over <paramref name="maxBytes"/> or one that <see cref="LinkJson"/> can't read, which
    /// closes it from here.</summary>
    public static async Task<T?> ReadAsync<T>(WebSocket socket, CancellationToken cancellationToken,
        int maxBytes = LinkProtocol.MaxMessageBytes)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(socket);
        using MemoryStream message = new();
        byte[] chunk = new byte[ChunkBytes];
        while (true)
        {
            WebSocketReceiveResult read = await socket.ReceiveAsync(new ArraySegment<byte>(chunk), cancellationToken);
            if (read.MessageType == WebSocketMessageType.Close)
            {
                await CloseAsync(socket, WebSocketCloseStatus.NormalClosure, cancellationToken);
                return null;
            }

            if (read.MessageType != WebSocketMessageType.Text)
            {
                await CloseAsync(socket, WebSocketCloseStatus.InvalidMessageType, cancellationToken);
                return null;
            }

            if (message.Length + read.Count > maxBytes)
            {
                await CloseAsync(socket, WebSocketCloseStatus.MessageTooBig, cancellationToken);
                return null;
            }

            message.Write(chunk, 0, read.Count);
            if (!read.EndOfMessage)
            {
                continue;
            }

            try
            {
                return LinkJson.Read<T>(message.ToArray());
            }
            catch (JsonException)
            {
                await CloseAsync(socket, WebSocketCloseStatus.InvalidPayloadData, cancellationToken);
                return null;
            }
        }
    }

    /// <summary>Says that this end is done, without waiting for the other end. The reason is a code, never a
    /// text.</summary>
    public static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync(status, statusDescription: null, cancellationToken);
            }
        }
        catch (Exception exception) when (IsConnectionEnd(exception))
        {
            // It is over already.
        }
    }

    /// <summary>True for what a socket throws when the connection ended under a call, or the call was
    /// cancelled.</summary>
    public static bool IsConnectionEnd(Exception exception)
    {
        return exception is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException
            or InvalidOperationException;
    }
}
