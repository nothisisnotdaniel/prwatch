namespace PRWatch;

/// <summary>One checked request from the web app: the PR's root kind (<see cref="RootKinds"/>), the action (one of
/// <see cref="PrRules.Requests"/>), the project (one of that root's), the PR number and the head the user saw;
/// <see cref="Consent"/> is the body's value for <c>review</c> and <c>false</c> otherwise.</summary>
internal sealed record PrRequest(string Root, string Action, string Project, int Number, string HeadSha,
    bool Consent);
