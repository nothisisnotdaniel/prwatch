using System.Globalization;

namespace PRWatch.Link;

/// <summary>The fixed values of the connection between the two programs (<c>docs/worker-link.md</c>).</summary>
internal static class LinkProtocol
{
    /// <summary>The page server's route that the worker connects to.</summary>
    public const string Route = "/api/worker";

    /// <summary>The number of the way the two programs talk. Two programs connect only with the same one, whatever
    /// their versions. Raise it with every change of a message, a signed text or their meaning, and add the contract
    /// file of the new number (<c>docs/worker-link.md</c>).</summary>
    public const int Number = 1;

    /// <summary>The header with the sender's <see cref="Number"/>: the worker's in its request, the page server's in a
    /// refusal.</summary>
    public const string NumberHeader = "PRWatch-Link";

    /// <summary>The largest message; a larger one closes the connection.</summary>
    public const int MaxMessageBytes = 8 * 1024 * 1024;
}

/// <summary>How the link numbers of a page server and a worker fit.</summary>
internal enum LinkFit
{
    Same,
    WorkerOlder,
    PageOlder,

    /// <summary>The other side sent no valid number.</summary>
    Invalid,
}

/// <summary>Reads and compares link numbers (<see cref="LinkProtocol.Number"/>). Pure.</summary>
internal static class LinkNumber
{
    private const int MaxDigits = 9;

    /// <summary><paramref name="number"/> in the one form that is valid in the header and in a signed text.</summary>
    public static string Text(int number)
    {
        return number.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>For the page server, which has <paramref name="page"/>: the values of the header in a worker's request.
    /// A worker from before the number sends none.</summary>
    public static LinkFit OfWorker(IReadOnlyList<string?> values, int page)
    {
        ArgumentNullException.ThrowIfNull(values);
        return values.Count == 0 ? LinkFit.WorkerOlder : Compare(Read(values), page);
    }

    /// <summary>For the worker, which has <paramref name="worker"/>: the values of the header in the page server's
    /// <c>409</c>. A page server from before the number sends none.</summary>
    public static LinkFit OfPage(IReadOnlyList<string?> values, int worker)
    {
        ArgumentNullException.ThrowIfNull(values);
        return values.Count == 0 ? LinkFit.PageOlder : Compare(worker, Read(values));
    }

    private static LinkFit Compare(int? worker, int? page)
    {
        return worker is null || page is null ? LinkFit.Invalid
            : worker < page ? LinkFit.WorkerOlder
            : worker > page ? LinkFit.PageOlder
            : LinkFit.Same;
    }

    /// <summary>The number in the header's values: 1 to 9 ASCII digits without a leading zero, given once; else
    /// <c>null</c>.</summary>
    private static int? Read(IReadOnlyList<string?> values)
    {
        return values is [{ Length: > 0 and <= MaxDigits } text] && text[0] != '0' && text.All(char.IsAsciiDigit)
            ? int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture)
            : null;
    }
}

/// <summary>One call from the page server to the worker: a tap, a settings change, a step of
/// registering a device or, with none of them, the question for the <see cref="WorkerState"/>.</summary>
internal sealed record LinkCall
{
    public required long Id { get; init; }

    public RequestCommand? Request { get; init; }

    public SettingsCommand? Settings { get; init; }

    public DeviceCommand? Device { get; init; }
}

/// <summary>The worker's answer to the <see cref="LinkCall"/> with the same <see cref="Id"/>: exactly the part that
/// was asked for.</summary>
internal sealed record LinkAnswer
{
    public required long Id { get; init; }

    public WorkerState? State { get; init; }

    public RequestAnswer? Request { get; init; }

    public SettingsAnswer? Settings { get; init; }

    public DeviceAnswer? Device { get; init; }

    /// <summary>True when this holds what <paramref name="call"/> asked for and nothing else.</summary>
    public bool Fits(LinkCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return Request is not null == call.Request is not null
            && Settings is not null == call.Settings is not null
            && Device is not null == call.Device is not null
            && State is not null == (call.Request is null && call.Settings is null && call.Device is null);
    }
}

/// <summary>The worker gave no answer: <see cref="Code"/> is one of <see cref="LinkErrors.All"/>.</summary>
internal sealed class WorkerLinkException : Exception
{
    public WorkerLinkException(string code)
        : base(code)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>The fixed codes of a call without an answer.</summary>
internal static class LinkErrors
{
    /// <summary>No worker is connected; nothing was sent.</summary>
    public const string NotRunning = "worker_not_running";

    /// <summary>A tap, a settings change or a device's registration was sent, and no answer came. It may have been
    /// carried out.</summary>
    public const string NoAnswer = "worker_no_answer";

    public static readonly string[] All = [NotRunning, NoAnswer];
}
