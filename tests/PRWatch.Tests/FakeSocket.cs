using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>A WebSocket without a network: the test hands in what the other end sends (<see cref="Say{T}"/>,
/// <see cref="SayRaw"/>, <see cref="End"/>, <see cref="Break"/>) and takes what this end sent
/// (<see cref="NextSentAsync{T}"/>).</summary>
internal sealed class FakeSocket : WebSocket
{
    private readonly Channel<(byte[] Bytes, WebSocketMessageType Type)> incoming =
        Channel.CreateUnbounded<(byte[] Bytes, WebSocketMessageType Type)>();

    private readonly BlockingCollection<byte[]> sent = [];

    private byte[] rest = [];

    private WebSocketMessageType restType;

    private WebSocketState state = WebSocketState.Open;

    private WebSocketCloseStatus? closeStatus;

    public override WebSocketCloseStatus? CloseStatus => closeStatus;

    public override string? CloseStatusDescription => null;

    public override WebSocketState State => state;

    public override string? SubProtocol => null;

    /// <summary>How many messages this end sent that the test has not taken.</summary>
    public int Untaken => sent.Count;

    public void Say<T>(T message)
        where T : class
    {
        SayRaw(LinkJson.Write(message));
    }

    public void SayRaw(byte[] bytes, WebSocketMessageType type = WebSocketMessageType.Text)
    {
        Assert.True(incoming.Writer.TryWrite((bytes, type)));
    }

    /// <summary>The other end closes the connection.</summary>
    public void End()
    {
        SayRaw([], WebSocketMessageType.Close);
    }

    /// <summary>The connection breaks without a close.</summary>
    public void Break()
    {
        incoming.Writer.Complete(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));
    }

    public async Task<T> NextSentAsync<T>()
        where T : class
    {
        byte[]? bytes = null;
        await WatcherRig.WaitFor(() => Task.FromResult(sent.TryTake(out bytes)), "a message");
        return LinkJson.Read<T>(bytes!);
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer,
        CancellationToken cancellationToken)
    {
        if (rest.Length == 0)
        {
            try
            {
                (rest, restType) = await incoming.Reader.ReadAsync(cancellationToken);
            }
            catch (ChannelClosedException exception) when (exception.InnerException is { } reason)
            {
                throw reason;
            }
        }

        if (restType == WebSocketMessageType.Close)
        {
            state = WebSocketState.CloseReceived;
            return new WebSocketReceiveResult(0, restType, endOfMessage: true);
        }

        int count = Math.Min(rest.Length, buffer.Count);
        rest.AsSpan(0, count).CopyTo(buffer);
        rest = rest[count..];
        return new WebSocketReceiveResult(count, restType, rest.Length == 0);
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(WebSocketMessageType.Text, messageType);
        Assert.True(endOfMessage);
        sent.Add([.. buffer], CancellationToken.None);
        return Task.CompletedTask;
    }

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
        CancellationToken cancellationToken)
    {
        this.closeStatus = closeStatus;
        Assert.Null(statusDescription);
        state = WebSocketState.CloseSent;
        return Task.CompletedTask;
    }

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
        CancellationToken cancellationToken)
    {
        return CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
    }

    public override void Abort()
    {
        state = WebSocketState.Aborted;
        // As a real one: a read that waits ends.
        incoming.Writer.TryComplete(new WebSocketException(WebSocketError.InvalidState));
    }

    public override void Dispose()
    {
        state = WebSocketState.Closed;
    }
}
