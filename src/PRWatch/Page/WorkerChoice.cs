using System.Collections.Immutable;
using Microsoft.Extensions.Primitives;
using PRWatch.Link;

namespace PRWatch.Page;

/// <summary>The worker that a request means.</summary>
/// <param name="Link">The way to it.</param>
/// <param name="Id">The machine's <see cref="KnownWorker.GetId"/>; <c>null</c> for the only worker of one
/// machine.</param>
internal sealed record ChosenWorker(IWorkerLink Link, string? Id);

/// <summary>Which worker a request of the page means (<c>docs/several-workers.md</c>). On one machine it is the only
/// one. With <c>--RemoteWorkers true</c> the query <see cref="Query"/> names a paired machine by its
/// <see cref="KnownWorker.GetId"/>; without it the request means the only paired one. A request that names none of
/// them reaches no worker.</summary>
internal static class WorkerChoice
{
    public const string Query = "worker";

    /// <summary>Several machines are paired and the request names none.</summary>
    public const string Required = "worker_required";

    /// <summary>The request names no paired machine.</summary>
    public const string Unknown = "unknown_worker";

    /// <summary>The worker that <paramref name="context"/>'s request means, or <c>null</c> with <see cref="Required"/>
    /// or <see cref="Unknown"/>. Throws <see cref="LinkErrors.NotRunning"/> while no machine is paired.</summary>
    public static ChosenWorker? Find(HttpContext context, out string error)
    {
        ArgumentNullException.ThrowIfNull(context);
        IServiceProvider services = context.RequestServices;
        bool named = context.Request.Query.TryGetValue(Query, out StringValues given);
        error = Unknown;
        if (services.GetService<Pairings>() is not { } pairings)
        {
            return named ? null : new ChosenWorker(services.GetRequiredService<IWorkerLink>(), null);
        }

        ImmutableArray<KnownWorker> known = pairings.Known;
        KnownWorker? chosen;
        if (named)
        {
            string? id = given.Count == 1 ? given[0] : null;
            chosen = known.FirstOrDefault(worker => worker.GetId() == id);
        }
        else
        {
            error = Required;
            chosen = known.Length switch
            {
                0 => throw new WorkerLinkException(LinkErrors.NotRunning),
                1 => known[0],
                _ => null,
            };
        }

        return chosen is null
            ? null
            : new ChosenWorker(services.GetRequiredService<RemoteWorkers>().Of(chosen.Key), chosen.GetId());
    }
}
