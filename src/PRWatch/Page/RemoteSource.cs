using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Primitives;

namespace PRWatch.Page;

/// <summary>The device that a <c>/worker</c> request comes from: the address that <c>tailscale serve</c> writes into
/// <c>X-Forwarded-For</c>. It is the last comma-separated entry of the last such field, trimmed, when that is an IP
/// address in its normal written form (an IPv4-mapped IPv6 address counts as its IPv4 one). Anything else, a missing
/// header included, is the one shared <see cref="None"/> device. The connection's own address is never used: behind
/// <c>tailscale serve</c> it is always loopback. The header counts only because the page server listens on loopback
/// behind <c>tailscale serve</c>, which sets it; a program on the page server's machine can forge it. The last entry is
/// taken so that a value a device sends along doesn't count, whether Tailscale replaces the field or appends to
/// it.</summary>
internal static class RemoteSource
{
    public const string HeaderName = "X-Forwarded-For";

    /// <summary>The one device of every request without a valid address; no IP address is written like this.</summary>
    public const string None = "-";

    /// <summary>The device of <paramref name="request"/>.</summary>
    public static string Of(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Of(request.Headers[HeaderName]);
    }

    /// <summary>The device of the <c>X-Forwarded-For</c> fields <paramref name="fields"/>, in their order.</summary>
    public static string Of(StringValues fields)
    {
        if (fields.Count == 0 || fields[fields.Count - 1] is not { } last)
        {
            return None;
        }

        string entry = last[(last.LastIndexOf(',') + 1)..].Trim();
        if (entry.Length == 0 || !IPAddress.TryParse(entry, out IPAddress? parsed))
        {
            return None;
        }

        // The normal written form only: "1" or "0x7f.1" parse as addresses too, but aren't written so by Tailscale.
        if (!string.Equals(parsed.ToString(), entry, StringComparison.OrdinalIgnoreCase))
        {
            return None;
        }

        return parsed.AddressFamily == AddressFamily.InterNetworkV6 && parsed.IsIPv4MappedToIPv6
            ? parsed.MapToIPv4().ToString()
            : parsed.ToString();
    }
}
