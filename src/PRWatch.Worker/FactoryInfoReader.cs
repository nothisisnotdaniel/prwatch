using System.Text;
using System.Text.Json;

namespace PRWatch;

/// <summary>Reads what a factory root offers (<see cref="FactoryInfo"/>) from its folders and its
/// <c>factory/modes.json</c>.</summary>
internal static class FactoryInfoReader
{
    public const long MaxModesBytes = 256 * 1024;

    /// <summary>Reads the root when <see cref="SettingsRules.IsFactoryRoot"/> accepts it, else
    /// <see cref="FactoryInfo.Empty"/>. A <c>modes.json</c> that can't be read gives the projects and no modes.</summary>
    public static FactoryInfo Read(string? root)
    {
        if (root is null || !SettingsRules.IsFactoryRoot(root))
        {
            return FactoryInfo.Empty;
        }

        List<string> projects = [.. ProjectFinder.Find(root).Select(project => project.Name), FactoryInfo.FactoryProject];
        projects.Sort(StringComparer.OrdinalIgnoreCase);
        List<string> modes = [];
        Dictionary<string, string?> models = new(StringComparer.Ordinal);
        string? defaultMode = null;
        string? text = OperatingSystem.IsWindows()
            ? ReadOnWindows(root)
            : SafeFileReader.ReadText(Path.Combine(root, "factory", "modes.json"), MaxModesBytes);
        if (text is not null)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
                JsonElement top = document.RootElement;
                if (top.ValueKind == JsonValueKind.Object
                    && top.TryGetProperty("modes", out JsonElement all)
                    && all.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty mode in EnumerateModes(all))
                    {
                        modes.Add(mode.Name);
                        models[mode.Name] = ReviewerModel(mode.Value);
                    }

                    if (top.TryGetProperty("default", out JsonElement value)
                        && value.ValueKind == JsonValueKind.String
                        && models.ContainsKey(value.GetString()!))
                    {
                        defaultMode = value.GetString();
                    }
                }
            }
            catch (JsonException)
            {
                modes.Clear();
                models.Clear();
            }
        }

        modes.Sort(StringComparer.Ordinal);
        return new FactoryInfo(projects, modes, defaultMode, models);
    }

    /// <summary>The file read without following a link at <c>factory</c> or at the file.</summary>
    private static string? ReadOnWindows(string root)
    {
        byte[]? bytes = FolderHandleWriter.ReadNoFollow(root, ["factory"], "modes.json", (int)MaxModesBytes);
        return bytes is null || bytes.Length > MaxModesBytes ? null : Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
    }

    private static IEnumerable<JsonProperty> EnumerateModes(JsonElement all)
    {
        return all.EnumerateObject().Where(mode => mode.Value.ValueKind == JsonValueKind.Object);
    }

    private static string? ReviewerModel(JsonElement mode)
    {
        return mode.TryGetProperty("models", out JsonElement models)
            && models.ValueKind == JsonValueKind.Object
            && models.TryGetProperty("reviewer-code", out JsonElement model)
            && model.ValueKind == JsonValueKind.String
                ? model.GetString()
                : null;
    }
}
