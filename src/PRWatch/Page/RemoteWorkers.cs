using System.Net.WebSockets;
using PRWatch.Link;

namespace PRWatch.Page;

/// <summary>What the page shows of the worker on another machine: the last one that was connected.</summary>
internal sealed record RemoteView
{
    public static readonly RemoteView None = new() { Connected = false, HasState = false };

    public required bool Connected { get; init; }

    public string? Name { get; init; }

    /// <summary>When its last connection ended; <c>null</c> while it is connected.</summary>
    public DateTimeOffset? LastConnectedAt { get; init; }

    public required bool HasState { get; init; }
}

/// <summary>The page's <see cref="IWorkerLink"/> to a worker on another machine. One paired worker is connected at a time;
/// a new connection with the same key takes the place of the old one. The worker's state is asked for on connect and every
/// <see cref="StateEvery"/>, and the last answer stays, by the worker's key and in memory only, for the time without a
/// connection. A tap or settings change is never kept: it goes to the connected worker or is refused.</summary>
internal sealed class RemoteWorkers : IWorkerLink
{
    public static readonly TimeSpan StateEvery = TimeSpan.FromSeconds(60);

    private readonly object gate = new();

    private readonly WorkerConnection connection;

    private readonly TimeProvider time;

    private readonly Dictionary<string, Seen> seen = new(StringComparer.Ordinal);

    private Place? place;

    /// <summary>The worker that was connected last.</summary>
    private Seen? shown;

    public RemoteWorkers(WorkerConnection connection, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(time);
        this.connection = connection;
        this.time = time;
    }

    public RemoteView View
    {
        get
        {
            lock (gate)
            {
                return shown is null ? RemoteView.None : new RemoteView
                {
                    Connected = shown.ConnectedBy is not null,
                    Name = shown.Name,
                    LastConnectedAt = shown.ConnectedBy is null ? shown.LastConnectedAt : null,
                    HasState = shown.State is not null,
                };
            }
        }
    }

    /// <summary>The connected worker's state, else the last one it reported.</summary>
    public async Task<WorkerState> GetStateAsync()
    {
        Place? asked;
        lock (gate)
        {
            asked = place;
        }

        try
        {
            WorkerState state = await connection.GetStateAsync();
            lock (gate)
            {
                if (asked is not null && shown?.ConnectedBy == asked)
                {
                    shown.State = state;
                }
            }

            return state;
        }
        catch (WorkerLinkException)
        {
            lock (gate)
            {
                if (shown?.State is { } last)
                {
                    return last;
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

    /// <summary>Calls <paramref name="accept"/> and uses <paramref name="socket"/> for the calls until it ends; false,
    /// with nothing done, while another worker is connected.</summary>
    public async Task<bool> RunAsync(KnownWorker worker, WebSocket socket, Func<Task> accept,
        CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(accept);
        Place mine = new(worker.Key, socket);
        Place? old;
        lock (gate)
        {
            old = place;
            if (old is not null && old.Key != worker.Key)
            {
                return false;
            }

            place = mine;
        }

        old?.Socket.Abort();
        using CancellationTokenSource ended = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try
        {
            await accept();
            Task calls;
            lock (gate)
            {
                if (place != mine)
                {
                    return true;
                }

                Show(worker, mine);
                calls = connection.RunAsync(socket, stopping);
            }

            Task asking = KeepAskingAsync(ended.Token);
            await calls;
            await ended.CancelAsync();
            await asking;
        }
        finally
        {
            Leave(mine);
        }

        return true;
    }

    private void Show(KnownWorker worker, Place mine)
    {
        if (!seen.TryGetValue(worker.Key, out Seen? now))
        {
            now = new Seen();
            seen.Add(worker.Key, now);
        }

        now.Name = worker.Name;
        now.ConnectedBy = mine;
        shown = now;
    }

    private void Leave(Place mine)
    {
        lock (gate)
        {
            if (place == mine)
            {
                place = null;
            }

            if (shown?.ConnectedBy == mine)
            {
                shown.ConnectedBy = null;
                shown.LastConnectedAt = time.GetUtcNow();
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

    /// <summary>The one place for a connected worker.</summary>
    private sealed class Place
    {
        public Place(string key, WebSocket socket)
        {
            Key = key;
            Socket = socket;
        }

        public string Key { get; }

        public WebSocket Socket { get; }
    }

    /// <summary>What is known of one worker since the start.</summary>
    private sealed class Seen
    {
        public string Name { get; set; } = "";

        public Place? ConnectedBy { get; set; }

        public DateTimeOffset? LastConnectedAt { get; set; }

        public WorkerState? State { get; set; }
    }
}
