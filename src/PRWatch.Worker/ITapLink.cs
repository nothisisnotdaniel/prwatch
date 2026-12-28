using PRWatch.Link;

namespace PRWatch;

/// <summary>Where a tap or a settings change reached the worker from. The worker sets it from the connection that
/// carried the call; nothing in the message says it.</summary>
internal enum TapOrigin
{
    /// <summary>A page server on another machine, or unknown: nothing proves that it is the user's.</summary>
    Remote,

    /// <summary>The page server on this machine, whose routes need the access token.</summary>
    Local,
}

/// <summary>The worker's end of the link with the origin of a tap or a settings change. The calls of
/// <see cref="IWorkerLink"/>, which have none, count as <see cref="TapOrigin.Remote"/>.</summary>
internal interface ITapLink : IWorkerLink
{
    public Task<RequestAnswer> SubmitRequestAsync(RequestCommand command, TapOrigin origin);

    public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command, TapOrigin origin);
}
