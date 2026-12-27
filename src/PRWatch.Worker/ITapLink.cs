using PRWatch.Link;

namespace PRWatch;

/// <summary>Where a tap reached the worker from. The worker sets it from the connection that carried the call; nothing in
/// the message says it.</summary>
internal enum TapOrigin
{
    /// <summary>A page server on another machine, or unknown: nothing proves that the tap is the user's.</summary>
    Remote,

    /// <summary>The page server on this machine, whose routes need the access token.</summary>
    Local,
}

/// <summary>The worker's end of the link with the origin of a tap. <see cref="IWorkerLink.SubmitRequestAsync"/>, which
/// has none, counts as <see cref="TapOrigin.Remote"/>.</summary>
internal interface ITapLink : IWorkerLink
{
    public Task<RequestAnswer> SubmitRequestAsync(RequestCommand command, TapOrigin origin);
}
