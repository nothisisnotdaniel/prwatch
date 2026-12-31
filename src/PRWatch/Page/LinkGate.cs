using PRWatch.Link;

namespace PRWatch.Page;

/// <summary>Lets a worker through to the page server only with the page server's link number
/// (<see cref="LinkProtocol.Number"/>), and keeps in memory when it last refused one because either side is too old.
/// Both routes for workers ask it before the WebSocket opens.</summary>
internal sealed class LinkGate
{
    public const string OtherNumber = "other_number";

    public const string BadNumber = "bad_number";

    /// <summary>How long the page is told of a refusal.</summary>
    public static readonly TimeSpan Shown = TimeSpan.FromMinutes(2);

    private readonly TimeProvider time;

    /// <summary>When a worker that is too old was refused last, in UTC ticks; 0 for never.</summary>
    private long olderWorkerTicks;

    /// <summary>The same for a worker that this page server is too old for.</summary>
    private long olderPageTicks;

    /// <param name="number">Always <see cref="LinkProtocol.Number"/> in production; only tests give another.</param>
    /// <param name="time">The clock.</param>
    public LinkGate(int number, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        Number = number;
        this.time = time;
    }

    /// <summary>The page server's link number.</summary>
    public int Number { get; }

    /// <summary>The time of the last refusal of a worker that is too old, while it is newer than
    /// <see cref="Shown"/>.</summary>
    public DateTimeOffset? OlderWorkerAt => Recent(ref olderWorkerTicks);

    /// <summary>The same for a worker that this page server is too old for.</summary>
    public DateTimeOffset? OlderPageAt => Recent(ref olderPageTicks);

    /// <summary>True for a request with the page server's number. Any other is answered here: <c>400 bad_number</c> for
    /// one that isn't valid, else <c>409 other_number</c> with the page server's number.</summary>
    public async Task<bool> AdmitAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        switch (LinkNumber.OfWorker(context.Request.Headers[LinkProtocol.NumberHeader], Number))
        {
            case LinkFit.Same:
                return true;
            case LinkFit.WorkerOlder:
                Interlocked.Exchange(ref olderWorkerTicks, time.GetUtcNow().UtcTicks);
                break;
            case LinkFit.PageOlder:
                Interlocked.Exchange(ref olderPageTicks, time.GetUtcNow().UtcTicks);
                break;
            default:
                await WorkerRoute.Refuse(context, StatusCodes.Status400BadRequest, BadNumber);
                return false;
        }

        await RefuseConflictAsync(context, OtherNumber);
        return false;
    }

    /// <summary>Answers <c>409</c> with the page server's number. Without it, a worker would take the page server for
    /// one from before the number.</summary>
    public Task RefuseConflictAsync(HttpContext context, string code)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Headers[LinkProtocol.NumberHeader] = LinkNumber.Text(Number);
        return WorkerRoute.Refuse(context, StatusCodes.Status409Conflict, code);
    }

    private DateTimeOffset? Recent(ref long since)
    {
        long ticks = Interlocked.Read(ref since);
        DateTimeOffset at = new(ticks, TimeSpan.Zero);
        return ticks != 0 && time.GetUtcNow() - at < Shown ? at : null;
    }
}
