using System.Net.WebSockets;
using PRWatch.Link;

namespace PRWatch.Page;

/// <summary>What the page shows of the connection of a worker on another machine.</summary>
internal sealed record RemoteView
{
    public static readonly RemoteView None = new() { Connected = false, HasState = false };

    public required bool Connected { get; init; }

    /// <summary>When its last connection ended; <c>null</c> while it is connected.</summary>
    public DateTimeOffset? LastConnectedAt { get; init; }

    public required bool HasState { get; init; }
}

/// <summary>The workers on other machines that were connected since the start, each by its public key and with a
/// connection and a last state of its own (<see cref="RemoteMachine"/>), in memory only. Who may be in here is decided
/// under the lock of <see cref="Pairings"/>: it calls <see cref="Take"/> and <see cref="Drop"/>.</summary>
internal sealed class RemoteWorkers
{
    private readonly object gate = new();

    private readonly TimeProvider time;

    private readonly WaitingTaps waiting;

    private readonly Dictionary<string, RemoteMachine> machines = new(StringComparer.Ordinal);

    private long connects;

    public RemoteWorkers(TimeProvider time, WaitingTaps waiting)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(waiting);
        this.time = time;
        this.waiting = waiting;
    }

    /// <summary>The machine with the public key <paramref name="key"/>. One that was never connected since the start is
    /// away and has no state.</summary>
    public RemoteMachine Of(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (gate)
        {
            return machines.GetValueOrDefault(key) ?? New(key);
        }
    }

    /// <summary>Gives <paramref name="socket"/> the place of the machine with <paramref name="key"/>, and ends the
    /// connection that had it. No other machine is touched.</summary>
    public RemotePlace Take(string key, WebSocket socket)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(socket);
        lock (gate)
        {
            if (!machines.TryGetValue(key, out RemoteMachine? machine))
            {
                machine = New(key);
                machines.Add(key, machine);
            }

            return machine.Take(socket);
        }
    }

    /// <summary>Forgets the machine with <paramref name="key"/>: its connection ends, a handshake that has its place
    /// too, and its state and its waiting taps go. When it pairs again it starts anew.</summary>
    public void Drop(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (gate)
        {
            if (machines.Remove(key, out RemoteMachine? machine))
            {
                machine.Drop();
            }
        }

        waiting.Remove(KnownWorker.IdOf(key));
    }

    private RemoteMachine New(string key)
    {
        string id = KnownWorker.IdOf(key);
        return new RemoteMachine(time, NextConnect, (machine, ended) => waiting.SendAsync(id, machine, ended));
    }

    private long NextConnect()
    {
        return Interlocked.Increment(ref connects);
    }
}

/// <summary>One connection's hold on the place of its machine.</summary>
internal sealed class RemotePlace
{
    public RemotePlace(RemoteMachine machine, WebSocket socket)
    {
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(socket);
        Machine = machine;
        Socket = socket;
    }

    public RemoteMachine Machine { get; }

    public WebSocket Socket { get; }
}

/// <summary>The page's <see cref="IWorkerLink"/> to one worker on another machine. A new connection takes the place of
/// its old one. The worker's state is asked for on connect and every <see cref="StateEvery"/>, and the last answer stays
/// for the time without a connection. No call is kept: it goes to the connected worker or is refused. The taps that
/// <see cref="WaitingTaps"/> kept are sent while a worker is connected.</summary>
internal sealed class RemoteMachine : IWorkerLink, IWaitingSetup
{
    public static readonly TimeSpan StateEvery = TimeSpan.FromSeconds(60);

    private readonly object gate = new();

    private readonly WorkerConnection connection;

    private readonly TimeProvider time;

    private readonly Func<long> nextConnect;

    private readonly Func<RemoteMachine, CancellationToken, Task> sendWaiting;

    /// <summary>The newest connection, from its handshake on.</summary>
    private RemotePlace? place;

    /// <summary>The connection that was accepted and is shown as connected.</summary>
    private RemotePlace? connectedBy;

    private DateTimeOffset? lastConnectedAt;

    private long connectNumber;

    private WorkerState? lastState;

    private bool dropped;

    /// <param name="time">The clock.</param>
    /// <param name="nextConnect">Gives the number of a new connection.</param>
    /// <param name="sendWaiting">Sends the machine's waiting taps until the connection ends.</param>
    public RemoteMachine(TimeProvider time, Func<long> nextConnect,
        Func<RemoteMachine, CancellationToken, Task> sendWaiting)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(nextConnect);
        ArgumentNullException.ThrowIfNull(sendWaiting);
        this.sendWaiting = sendWaiting;
        connection = new WorkerConnection(time);
        this.time = time;
        this.nextConnect = nextConnect;
    }

    public RemoteView View
    {
        get
        {
            lock (gate)
            {
                return new RemoteView
                {
                    Connected = connectedBy is not null,
                    LastConnectedAt = connectedBy is null ? lastConnectedAt : null,
                    HasState = lastState is not null,
                };
            }
        }
    }

    public WaitingSetup? LastSetup
    {
        get
        {
            lock (gate)
            {
                return lastState?.WaitingSetup;
            }
        }
    }

    /// <summary>Higher for a machine that connected later; 0 for one that never did.</summary>
    public long ConnectNumber
    {
        get
        {
            lock (gate)
            {
                return connectNumber;
            }
        }
    }

    /// <summary>The connected worker's state, else the last one it reported.</summary>
    public async Task<WorkerState> GetStateAsync()
    {
        RemotePlace? asked;
        lock (gate)
        {
            asked = connectedBy;
        }

        try
        {
            WorkerState state = await connection.GetStateAsync();
            lock (gate)
            {
                if (dropped)
                {
                    throw new WorkerLinkException(LinkErrors.NotRunning);
                }

                if (asked is not null && connectedBy == asked)
                {
                    lastState = state;
                }
            }

            return state;
        }
        catch (WorkerLinkException)
        {
            lock (gate)
            {
                if (lastState is not null)
                {
                    return lastState;
                }
            }

            throw;
        }
    }

    public Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
    {
        return connection.SubmitRequestAsync(command);
    }

    public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
    {
        return connection.ChangeSettingsAsync(command);
    }

    public Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
    {
        return connection.RegisterDeviceAsync(command);
    }

    /// <summary>For <see cref="RemoteWorkers.Take"/> only.</summary>
    public RemotePlace Take(WebSocket socket)
    {
        RemotePlace mine = new(this, socket);
        RemotePlace? old;
        lock (gate)
        {
            old = place;
            place = mine;
        }

        old?.Socket.Abort();
        return mine;
    }

    /// <summary>For <see cref="RemoteWorkers.Drop"/> only.</summary>
    public void Drop()
    {
        RemotePlace? old;
        lock (gate)
        {
            old = place;
            place = null;
            connectedBy = null;
            lastState = null;
            dropped = true;
        }

        old?.Socket.Abort();
    }

    /// <summary>Calls <paramref name="accept"/> and uses the socket of <paramref name="mine"/> for the calls until it
    /// ends. When the place was lost meanwhile, to a newer connection or because the machine was removed, no call uses
    /// it.</summary>
    public async Task RunAsync(RemotePlace mine, Func<Task> accept, CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(mine);
        ArgumentNullException.ThrowIfNull(accept);
        using CancellationTokenSource ended = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try
        {
            await accept();
            Task calls;
            lock (gate)
            {
                if (place != mine)
                {
                    return;
                }

                connectedBy = mine;
                connectNumber = nextConnect();
                calls = connection.RunAsync(mine.Socket, stopping);
            }

            Task asking = KeepAskingAsync(ended.Token);
            Task sending = sendWaiting(this, ended.Token);
            try
            {
                await calls;
            }
            finally
            {
                await ended.CancelAsync();
                await asking;
                await sending;
            }
        }
        finally
        {
            Leave(mine);
        }
    }

    private void Leave(RemotePlace mine)
    {
        lock (gate)
        {
            if (place == mine)
            {
                place = null;
            }

            if (connectedBy == mine)
            {
                connectedBy = null;
                lastConnectedAt = time.GetUtcNow();
            }
        }
    }

    private async Task KeepAskingAsync(CancellationToken ended)
    {
        try
        {
            while (true)
            {
                try
                {
                    await GetStateAsync();
                }
                catch (WorkerLinkException)
                {
                    // No answer yet: the next question may get one.
                }

                await Task.Delay(StateEvery, time, ended);
            }
        }
        catch (OperationCanceledException)
        {
            // The connection ended.
        }
    }
}
