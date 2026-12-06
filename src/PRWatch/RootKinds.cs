namespace PRWatch;

/// <summary>One row of the fixed <see cref="RootKinds"/> table: the kind's name (the key in the settings'
/// <c>roots</c> and the first part of every status key), its label in the web app, the review command's prefix
/// (documentation of the CLAUDE.md "Roots" table; only <see cref="ClaudeArgs.Prompt"/> for <c>claude</c> and
/// <see cref="GameArgs.Prompt"/> for <c>game</c> build a command), the bases its PRs must target and whether its
/// <c>claude</c> argv is measured and pinned. Both rows are pinned; a future row without a pinned argv starts
/// nothing: no check, no run, no ledger entry, no tap.</summary>
internal sealed record RootKind(string Name, string Label, string ReviewPrefix, bool ArgvPinned);

/// <summary>The fixed list of root kinds, in pick order. Only the user adds a row (CLAUDE.md, "Roots"); nothing in
/// the settings names a command, a flag or a tool list.</summary>
internal static class RootKinds
{
    public const string Claude = "claude";

    public const string Game = "game";

    public static readonly IReadOnlyList<RootKind> All =
    [
        new(Claude, "Claude", "/factory pr --headless --project", ArgvPinned: true),
        new(Game, "Game", "/game pr --headless --project", ArgvPinned: true),
    ];

    /// <summary>The kind names in table order.</summary>
    public static readonly IReadOnlyList<string> Names = [.. All.Select(kind => kind.Name)];

    /// <summary>The row of <paramref name="name"/>, or <c>null</c> for any other text.</summary>
    public static RootKind? Find(string? name)
    {
        return All.FirstOrDefault(kind => string.Equals(kind.Name, name, StringComparison.Ordinal));
    }

    /// <summary>True for a kind of the table.</summary>
    public static bool IsKind(string? name)
    {
        return Find(name) is not null;
    }

    /// <summary>True only for a kind of the table whose argv is pinned: only its PRs may start a run.</summary>
    public static bool IsReady(string? name)
    {
        return Find(name) is { ArgvPinned: true };
    }

    /// <summary>The kind's place in the table (pick order); an unknown kind sorts last.</summary>
    public static int Order(string? name)
    {
        for (int index = 0; index < All.Count; index++)
        {
            if (string.Equals(All[index].Name, name, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return All.Count;
    }
}
