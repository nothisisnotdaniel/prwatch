using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Link;

namespace PRWatch.Page;

/// <summary>The body of <c>GET /api/settings</c> and of a saved change. Pure: what the roots offer comes with the
/// worker's answer, so no root is read here.</summary>
internal static class SettingsView
{
    /// <summary>The settings as the API returns them: every shared field, and per kind of
    /// <see cref="RootKinds"/> in <c>roots</c> its fields (<c>path</c> <c>null</c> while unset) plus the read-only
    /// <c>effectiveMode</c>, <c>effectiveModel</c> (that mode's <c>reviewer-code</c> model), <c>knownProjects</c>
    /// and <c>knownModes</c>, each from that root's <paramref name="infos"/> only.</summary>
    public static JsonObject Build(Settings settings, RootInfos infos)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(infos);
        JsonObject view = (JsonObject)JsonSerializer.SerializeToNode(settings, PrWatchJson.Options)!;
        JsonObject roots = new();
        foreach (string kind in RootKinds.Names)
        {
            RootSettings root = settings.Root(kind);
            JsonObject entry = (JsonObject)JsonSerializer.SerializeToNode(root, PrWatchJson.Options)!;
            FactoryInfo info = infos.Get(kind);
            string? mode = root.ReviewerMode ?? info.DefaultMode;
            if (mode is not null && !info.Modes.Contains(mode, StringComparer.Ordinal))
            {
                mode = null;
            }

            string? model = mode is not null && info.ReviewerModels.TryGetValue(mode, out string? found)
                ? found
                : null;
            entry["effectiveMode"] = mode;
            entry["effectiveModel"] = model;
            entry["knownProjects"] = new JsonArray(
                [.. info.Projects.Select(name => (JsonNode?)JsonValue.Create(name))]);
            entry["knownModes"] = new JsonArray([.. info.Modes.Select(name => (JsonNode?)JsonValue.Create(name))]);
            roots[kind] = entry;
        }

        view["roots"] = roots;
        return view;
    }
}
