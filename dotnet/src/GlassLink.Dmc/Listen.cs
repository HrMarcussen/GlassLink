using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace GlassLink.Dmc;

/// <summary>Where the DMC's web server listens ("server.host" and "server.port"), and what to say when it cannot.</summary>
public static class Listen
{
    /// <summary>"0.0.0.0" in the configuration means every interface: IPv6 too, so that "localhost" (::1 first on Windows)
    /// connects at once instead of after a 2 s fallback to 127.0.0.1.</summary>
    public static string Url(string host, int port) => Everywhere(host) ? $"http://*:{port}" : $"http://{Bracketed(host)}:{port}";

    /// <summary>The status page's address on this PC: localhost, unless the DMC listens on one other address only.</summary>
    public static string LocalUrl(string host, int port) =>
        IPAddress.TryParse(host, out var ip) && !IPAddress.IsLoopback(ip) && !Everywhere(host) ? $"http://{Bracketed(host)}:{port}/" : $"http://localhost:{port}/";

    /// <summary>False for a host the web server does not understand: it then listens everywhere, which is worth saying.</summary>
    public static bool Understood(string host) => Everywhere(host) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out _);

    private static bool Everywhere(string host) => host is "0.0.0.0" or "::" or "*";

    private static string Bracketed(string host) => IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : host;

    /// <summary>Why the web server did not start, in words the user can act on.</summary>
    public static string Problem(Exception ex, string host, int port) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.AccessDenied } =>
            $"Windows does not give out port {port}: it is reserved (\"netsh int ipv4 show excludedportrange protocol=tcp\" lists the reserved ones) or another program has it for itself. " +
            "Choose another \"server.port\" in config.json.",
        SocketException { SocketErrorCode: SocketError.AddressNotAvailable } =>
            $"\"server.host\" in config.json is {host}, which is not an address of this PC (now). \"0.0.0.0\" listens on all of them.",
        ArgumentException or FormatException => $"{host}:{port} is not an address and port to listen on: check \"server.host\" and \"server.port\" in config.json (a port is 1 to 65535).",
        _ => $"{ex.Message} Is another program using port {port}? It can be changed with \"server.port\" in config.json.",
    };

    /// <summary>Asked before the DMC listens itself: a program that holds the port on one address only (WSL does it for
    /// 127.0.0.1). The DMC starts all the same, but that address then opens the other program.</summary>
    public static IPEndPoint? HeldByAnother(int port, IEnumerable<IPEndPoint>? listeners = null)
    {
        try
        {
            return (listeners ?? IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                .FirstOrDefault(e => e.Port == port && !e.Address.Equals(IPAddress.Any) && !e.Address.Equals(IPAddress.IPv6Any));
        }
        catch (NetworkInformationException)
        {
            return null;                                     // only for a line in the log
        }
    }
}
