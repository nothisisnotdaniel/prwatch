using System.Net.WebSockets;
using PRWatch.Link;

namespace PRWatch.Page;

/// <summary>A link that remembers, in memory only, what a tap is signed with, for the time without a worker.</summary>
internal interface IWaitingSetup
{
    /// <summary>What the worker's last state said; <c>null</c> without one, or when no tap can be signed.</summary>
    public WaitingSetup? LastSetup { get; }
}

/// <summary>The page server's end of the connection to the worker: an <see cref="IWorkerLink"/> over the one WebSocket
/// that the worker opened (<see cref="WorkerRoute"/>). Without a connected worker every call throws
/// <see cref="LinkErrors.NotRunning"/>; only <see cref="WaitingTaps"/> keeps anything for later. A tap, settings change
/// or registration whose answer doesn't come within <see cref="AnswerTimeout"/>, or before the connection ends, throws
/// <see cref="LinkErrors.NoAnswer"/> and is never sent again; a question for the state then throws <see
/// cref="LinkErrors.NotRunning"/>.</summary>
internal sealed class WorkerConnection : IWorkerLink, IWaitingSetup
{
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    private readonly object gate = new();

    private readonly TimeProvider time;

    private bool reserved;

    private Line? current;

    private DateTimeOffset connectedAt;

    private DateTimeOffset endedAt;

    private WaitingSetup? lastSetup;

    public WorkerConnection(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        this.time = time;
    }

    public WaitingSetup? LastSetup
    {
        get
        {
            lock (gate)
            {
                return lastSetup;
            }
        }
    }

    public async Task<WorkerState> GetStateAsync()
    {
        LinkAnswer answer = await AskAsync(new LinkCall { Id = 0 }, LinkErrors.NotRunning);
        WorkerState state = answer.State!;
        lock (gate)
        {
            lastSetup = state.WaitingSetup;
        }

        return state;
    }

    public async Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        LinkAnswer answer = await AskAsync(new LinkCall { Id = 0, Request = command }, LinkErrors.NoAnswer);
        return answer.Request!;
    }

    public async Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        LinkAnswer answer = await AskAsync(new LinkCall { Id = 0, Settings = command }, LinkErrors.NoAnswer);
        return answer.Settings!;
    }

    public async Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        LinkAnswer answer = await AskAsync(new LinkCall { Id = 0, Device = command }, LinkErrors.NoAnswer);
        return answer.Device!;
    }

    /// <summary>Takes the one place for a worker; false while another worker has it.</summary>
    public bool TryReserve()
    {
        lock (gate)
        {
            if (reserved)
            {
                return false;
            }

            reserved = true;
            return true;
        }
    }

    /// <summary>Gives the place of <see cref="TryReserve"/> back.</summary>
    public void Release()
    {
        lock (gate)
        {
            reserved = false;
        }
    }

    /// <summary>Uses <paramref name="socket"/> for the calls until it ends or <paramref name="stopping"/> is
    /// cancelled.</summary>
    public async Task RunAsync(WebSocket socket, CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(socket);
        Line line = new(socket, time);
        lock (gate)
        {
            current = line;
            connectedAt = time.GetUtcNow();
        }

        try
        {
            while (await LinkSocket.ReadAsync<LinkAnswer>(socket, stopping) is { } answer)
            {
                if (!line.Take(answer))
                {
                    await LinkSocket.CloseAsync(socket, WebSocketCloseStatus.InvalidPayloadData, stopping);
                    break;
                }
            }
        }
        catch (Exception exception) when (LinkSocket.IsConnectionEnd(exception))
        {
            // The connection ended.
        }
        finally
        {
            lock (gate)
            {
                // A connection that took this one's place meanwhile stays.
                if (current == line)
                {
                    current = null;
                    endedAt = time.GetUtcNow();
                }
            }

            line.End();
        }
    }

    /// <summary>How long the last connection that began at or after <paramref name="since"/> lasted, up to now when it
    /// is still open; zero without one.</summary>
    public TimeSpan ConnectedFor(DateTimeOffset since)
    {
        lock (gate)
        {
            if (connectedAt == default || connectedAt < since)
            {
                return TimeSpan.Zero;
            }

            return (current is null ? endedAt : time.GetUtcNow()) - connectedAt;
        }
    }

    private async Task<LinkAnswer> AskAsync(LinkCall call, string lostCode)
    {
        Line? line;
        lock (gate)
        {
            line = current;
        }

        if (line is null)
        {
            throw new WorkerLinkException(LinkErrors.NotRunning);
        }

        return await line.AskAsync(call) ?? throw new WorkerLinkException(lostCode);
    }

    /// <summary>One connection with the calls that wait for their answer.</summary>
    private sealed class Line
    {
        private readonly object gate = new();

        private readonly WebSocket socket;

        private readonly TimeProvider time;

        private readonly SemaphoreSlim sending = new(1, 1);

        private readonly Dictionary<long, Waiting> waiting = [];

        private long lastId;

        private bool ended;

        public Line(WebSocket socket, TimeProvider time)
        {
            this.socket = socket;
            this.time = time;
        }

        /// <summary>The answer to <paramref name="call"/>, or <c>null</c> when none came.</summary>
        public async Task<LinkAnswer?> AskAsync(LinkCall call)
        {
            Waiting mine;
            lock (gate)
            {
                if (ended)
                {
                    throw new WorkerLinkException(LinkErrors.NotRunning);
                }

                mine = new Waiting(call with { Id = ++lastId });
                waiting.Add(mine.Call.Id, mine);
            }

            using CancellationTokenSource timeout = new(AnswerTimeout, time);
            try
            {
                await sending.WaitAsync(timeout.Token);
                try
                {
                    await LinkSocket.SendAsync(socket, mine.Call, timeout.Token);
                }
                finally
                {
                    sending.Release();
                }

                return await mine.Answer.Task.WaitAsync(timeout.Token);
            }
            catch (Exception exception) when (LinkSocket.IsConnectionEnd(exception))
            {
                return null;
            }
            finally
            {
                lock (gate)
                {
                    waiting.Remove(mine.Call.Id);
                }
            }
        }

        /// <summary>Hands <paramref name="answer"/> to its call. An answer nobody waits for any more is dropped; false
        /// for one that doesn't fit its call.</summary>
        public bool Take(LinkAnswer answer)
        {
            lock (gate)
            {
                if (!waiting.TryGetValue(answer.Id, out Waiting? call))
                {
                    return true;
                }

                return answer.Fits(call.Call) && call.Answer.TrySetResult(answer);
            }
        }

        /// <summary>Ends every waiting call without an answer.</summary>
        public void End()
        {
            lock (gate)
            {
                ended = true;
                foreach (Waiting call in waiting.Values)
                {
                    call.Answer.TrySetResult(null);
                }
            }
        }
    }

    private sealed class Waiting
    {
        public Waiting(LinkCall call)
        {
            Call = call;
        }

        public LinkCall Call { get; }

        public TaskCompletionSource<LinkAnswer?> Answer { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
