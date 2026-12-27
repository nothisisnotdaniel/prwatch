using System.Globalization;
using System.Text.RegularExpressions;
using PRWatch.Link;

namespace PRWatch;

/// <summary>The text of the machines' labels: <c>prwatch: &lt;name&gt; &lt;first 8 hex digits of the machine's GUID&gt;</c>,
/// with the full GUID and, after a renewal, the PR number and a time in the description.</summary>
internal static partial class TagLabel
{
    public const string Prefix = "prwatch: ";

    /// <summary>GitHub allows 50 characters in a label: the prefix, the name, a space and the digits.</summary>
    public const int MaxName = 32;

    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>The label of the machine <paramref name="id"/> that is called <paramref name="machine"/>.</summary>
    public static string For(string machine, Guid id)
    {
        ArgumentNullException.ThrowIfNull(machine);
        string name = Spaces().Replace(machine, " ").Trim();
        name = name[..Math.Min(name.Length, MaxName)].Trim();
        return Prefix + (name.Length > 0 ? name : RemoteForms.FallbackName) + " " + id.ToString("N")[..8];
    }

    public static bool IsTag(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        return label.StartsWith(Prefix, StringComparison.Ordinal);
    }

    /// <summary>GitHub takes labels that differ only in case as the same one.</summary>
    public static bool IsSame(string label, string other)
    {
        return string.Equals(label, other, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The machine's name in a label read from GitHub, or <c>null</c> when it is none that may be shown
    /// (<see cref="RemoteForms.IsName"/>).</summary>
    public static string? MachineOf(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        Match match = Form().Match(label);
        string name = match.Groups["name"].Value;
        return match.Success && RemoteForms.IsName(name) ? name : null;
    }

    public static string Describe(Guid id)
    {
        return id.ToString("D");
    }

    /// <summary>The description after a renewal for PR <paramref name="number"/> at <paramref name="now"/>.</summary>
    public static string Describe(Guid id, int number, DateTimeOffset now)
    {
        return Describe(id) + " #" + number.ToString(CultureInfo.InvariantCulture)
            + " " + now.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);
    }

    /// <summary>True when <paramref name="description"/> holds a full GUID that isn't <paramref name="id"/>.</summary>
    public static bool IsOfAnother(string description, Guid id)
    {
        ArgumentNullException.ThrowIfNull(description);
        return FullId().Matches(description).Any(match => Guid.Parse(match.Value) != id);
    }

    /// <summary>The time of the last renewal for PR <paramref name="number"/>, or <c>null</c>.</summary>
    public static DateTimeOffset? RenewedAt(string description, int number)
    {
        ArgumentNullException.ThrowIfNull(description);
        Match match = Renewal().Match(description);
        return match.Success
            && int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int named)
            && named == number
            && DateTimeOffset.TryParseExact(match.Groups["time"].Value, TimeFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out DateTimeOffset time)
                ? time
                : null;
    }

    [GeneratedRegex(" +", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\Aprwatch: (?<name>.+) [0-9a-f]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Form();

    [GeneratedRegex("[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex FullId();

    [GeneratedRegex(" #(?<number>[0-9]{1,9}) (?<time>[0-9TZ:-]{20})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Renewal();
}
