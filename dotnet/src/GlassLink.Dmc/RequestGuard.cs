using System.Net;
using System.Net.NetworkInformation;
using Microsoft.AspNetCore.Http;

namespace GlassLink.Dmc;

/// <summary>
/// Who may do what through the HTTP API. The DMC listens on every interface so a phone can open the status page and
/// the viewer; that must not let a web page or another device change anything:
///   Host     a request must be addressed to this PC (localhost, its name or one of its addresses): a page that
///            re-points its own domain at 127.0.0.1 (DNS rebinding) is refused;
///   Origin   a request from a browser page on another site is refused (the header is absent for tools);
///   JSON     a POST must say Content-Type: application/json, which a foreign page cannot send without a CORS
///            preflight, and the DMC answers no preflight: no cross-site request forgery;
///   LAN      changes (POST, DELETE) come from this PC only, unless server.allow_lan_control is true; reading (the
///            page, /status, pictures, the viewer) stays open to the LAN.
/// </summary>
public static class RequestGuard
{
    private static readonly HashSet<string> Mutating = new(StringComparer.OrdinalIgnoreCase) { "POST", "PUT", "PATCH", "DELETE" };

    /// <summary>At most this many refusals are logged per DMC run.</summary>
    public const int MaxLogged = 100;

    /// <summary>A log line from what a client sent: no line breaks or other control characters (no forged log lines), at
    /// most 300 characters.</summary>
    public static string Printable(string text)
    {
        var clean = new string([.. text.Select(c => char.IsControl(c) ? '?' : c)]);
        return clean.Length <= 300 ? clean : clean[..300] + "...";
    }

    public static Func<RequestDelegate, RequestDelegate> Middleware(Func<bool> allowLanControl, Action<string> log)
    {
        var names = LocalNames();
        var refreshed = DateTime.UtcNow;
        var logged = new HashSet<string>();
        return next => async http =>
        {
            if ((DateTime.UtcNow - refreshed).TotalMinutes > 1)
            {
                names = LocalNames();                        // a new DHCP address or network is picked up
                refreshed = DateTime.UtcNow;
            }

            var reason = Check(http.Request, http.Connection.RemoteIpAddress, names, allowLanControl());
            if (reason is null)
            {
                await next(http);
                return;
            }

            lock (logged)
            {
                // once per source and kind of refusal, and never more than MaxLogged lines: neither a scanner nor random
                // paths can grow the log or this set without end
                var key = $"{http.Connection.RemoteIpAddress}|{reason.Split(':', '\'')[0]}";
                if (logged.Count < MaxLogged && logged.Add(key))
                {
                    log(Printable($"refused {http.Request.Method} {http.Request.Path} from {http.Connection.RemoteIpAddress}: {reason}"));
                    if (logged.Count == MaxLogged)
                    {
                        log("refused requests: further ones are not logged");
                    }
                }
            }

            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync(reason);
        };
    }

    /// <summary>Null when the request may go on, else the reason it may not (shown to the caller).</summary>
    public static string? Check(HttpRequest request, IPAddress? remote, IReadOnlySet<string> localNames, bool allowLanControl)
    {
        var host = request.Host.Host.Trim('[', ']').ToLowerInvariant();
        if (!localNames.Contains(host))
        {
            return $"this DMC answers only to its own names and addresses, not '{request.Host.Host}'";
        }

        // "null" is what a sandboxed frame or a local file sends: harmless for reading (the browser keeps the answer from
        // the page), but a WebSocket is not bound by that, so a page on any site could watch the live displays through one
        var mutating = Mutating.Contains(request.Method);
        var socket = request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase);
        if (request.Headers.Origin is { Count: > 0 } origins && origins.ToString() is { Length: > 0 } origin
            && (origin == "null" ? mutating || socket
                : !Uri.TryCreate(origin, UriKind.Absolute, out var o) || !string.Equals(o.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase)))
        {
            return "requests from other web sites are refused";
        }

        if (!mutating)
        {
            return null;
        }

        if (request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase)
            && !(request.ContentType ?? "").StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return "changes must be sent as application/json";
        }

        if (!allowLanControl && !IsThisPc(remote, localNames))
        {
            return "changes are accepted from this PC only (set server.allow_lan_control to true in config.json to allow other devices)";
        }

        // A name (the computer name, .local, the LAN's DNS suffix) can be answered by another device on the network, which
        // could serve a page under it and then point the name at this PC: changes need localhost or an address (review S5)
        if (!allowLanControl && host != "localhost" && !IPAddress.TryParse(host, out _))
        {
            return $"changes must be addressed to localhost or an address of this PC, not '{request.Host.Host}' (a name can be answered by another device)";
        }

        return null;
    }

    /// <summary>Headers on every answer: no guessing of content types, and the status page (the one with buttons) never
    /// inside another site's frame, where a page could trick a click on it (review S10). Viewers may be framed.</summary>
    public static Func<RequestDelegate, RequestDelegate> SecurityHeaders() => next => http =>
    {
        http.Response.Headers.XContentTypeOptions = "nosniff";
        if (http.Request.Path == "/")
        {
            http.Response.Headers.XFrameOptions = "DENY";
            http.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
        }

        return next(http);
    };

    /// <summary>A request from this PC itself (for what only its user may read, such as the diagnostics).</summary>
    public static bool FromThisPc(IPAddress? remote) => IsThisPc(remote, LocalNames());

    /// <summary>Loopback, or one of this PC's own addresses (the page opened through the LAN address on the sim PC).</summary>
    private static bool IsThisPc(IPAddress? remote, IReadOnlySet<string> localNames) =>
        remote is not null && (IPAddress.IsLoopback(remote) || localNames.Contains((remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote).ToString().ToLowerInvariant()));

    /// <summary>The names and addresses this PC answers to, lower case, IPv6 without brackets.</summary>
    public static IReadOnlySet<string> LocalNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "::1" };
        var machines = MachineNames();
        foreach (var machine in machines)
        {
            names.Add(machine);
            names.Add(machine + ".local");
        }

        try
        {
            var suffixes = NetworkInterface.GetAllNetworkInterfaces().Select(n => n.GetIPProperties().DnsSuffix)     // lan, fritz.box: the LAN's DNS
                .Append(IPGlobalProperties.GetIPGlobalProperties().DomainName).Where(s => s.Length > 0);
            foreach (var suffix in suffixes)
            {
                foreach (var machine in machines)
                {
                    names.Add($"{machine}.{suffix}".ToLowerInvariant());
                }
            }

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var properties = nic.GetIPProperties();

                foreach (var a in properties.UnicastAddresses)
                {
                    var text = a.Address.ToString().ToLowerInvariant();
                    names.Add(text);
                    if (text.IndexOf('%') is var pct and > 0)
                    {
                        names.Add(text[..pct]);              // fe80::1%12 is also typed as fe80::1
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // loopback and the machine name still work
        }

        return names;
    }

    /// <summary>This PC's names, lower case: the NetBIOS name (at most 15 characters) and the DNS host name, which is
    /// longer when the PC's name is (review DMC-2).</summary>
    public static IReadOnlyList<string> MachineNames()
    {
        var names = new List<string> { Environment.MachineName.ToLowerInvariant() };
        try
        {
            if (Dns.GetHostName().ToLowerInvariant() is { Length: > 0 } host && !names.Contains(host))
            {
                names.Add(host);
            }
        }
        catch (System.Net.Sockets.SocketException)
        {
            // the NetBIOS name still works
        }

        return names;
    }
}
