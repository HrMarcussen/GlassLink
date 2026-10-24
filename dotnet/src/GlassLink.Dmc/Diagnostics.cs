using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GlassLink.Capture;
using GlassLink.Capture.Windows;
using GlassLink.Sim;

namespace GlassLink.Dmc;

/// <summary>
/// One file to attach to an issue (status page System tab, or the tray menu): what the status page shows, the
/// configuration, the logs of the last days and a few facts about the PC. The user's name, the computer's name, its
/// network names and addresses are blanked out; nothing is sent anywhere, the user decides what to share.
/// </summary>
public static partial class Diagnostics
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string FileName => $"glasslink-diagnostics-{DateTime.Now:yyyy-MM-dd-HHmm}.zip";

    /// <summary>The zip for this DMC.</summary>
    public static byte[] Build(DmcRuntime dmc)
    {
        var files = new List<(string Name, string Text)>
        {
            ("README.txt", Readme),
            ("status.json", Api.Status(dmc).ToJsonString(Indented)),
            ("config.json", dmc.Config.Snapshot().ToJsonString(Indented)),
            ("system.txt", SystemFacts(dmc)),
        };
        files.AddRange(RecentLogs(Path.Combine(dmc.Root, "logs"), 3).Select(f => ($"logs/{Path.GetFileName(f)}", Tail(f))));
        var crash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassLink", "crash.log");
        if (File.Exists(crash))
        {
            files.Add(("logs/crash.log", Tail(crash)));
        }

        return Zip(files, Redactor(Environment.UserName, RequestGuard.MachineNames(), DnsSuffixes()));
    }

    /// <summary>The entries as a zip, every text through <paramref name="redact"/> first.</summary>
    public static byte[] Zip(IEnumerable<(string Name, string Text)> files, Func<string, string> redact)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
                writer.Write(redact(text));
            }
        }

        return memory.ToArray();
    }

    /// <summary>Blanks what says who or where the user is: the profile folder in paths (C:\Users\name, also with a space
    /// in it or in its short 8.3 form), e-mail addresses, the computer's names, its network domain names (as part of a
    /// host name, so "lan" or "home" elsewhere stays), IPv4 addresses (loopback and 0.0.0.0 stay) and IPv6 addresses (::1
    /// and :: stay). DU serials and display names stay: they are what a helper needs. A user name of fewer than
    /// <see cref="WholeWordUser"/> characters is blanked in paths only: as a word it would mangle the log (review DMC-3, DMC-4).</summary>
    public static Func<string, string> Redactor(string user, IEnumerable<string> machines, IEnumerable<string> domains)
    {
        var pcs = machines.Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(m => m.Length)
            .Select(m => new Regex($@"\b{Regex.Escape(m)}\b", RegexOptions.IgnoreCase)).ToList();
        // a domain of several labels (home.lan, fritz.box) as a whole name; one label (lan) only as the last part of a host name
        var names = domains.Where(d => d.Trim('.').Length > 0).Select(d => d.Trim('.')).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(d => d.Length)
            .Select(d => new Regex(d.Contains('.') ? $@"(?<![\w-]){Regex.Escape(d)}(?![\w-])" : $@"(?<=[\w-]\.){Regex.Escape(d)}(?![\w-])(?!\.[\w-])",
                RegexOptions.IgnoreCase)).ToList();
        var person = user.Length >= WholeWordUser ? new Regex($@"\b{Regex.Escape(user)}\b", RegexOptions.IgnoreCase) : null;
        return text =>
        {
            text = ProfilePath().Replace(text, m => m.Groups[1].Value + "<user>");
            text = Email().Replace(text, "<email>");
            text = Ipv6().Replace(text, m => IPAddress.TryParse(m.Value.Split('%')[0], out var a) && a.AddressFamily == AddressFamily.InterNetworkV6
                && !a.Equals(IPAddress.IPv6Loopback) && !a.Equals(IPAddress.IPv6Any) ? "<address>" : m.Value);
            text = Ipv4().Replace(text, m => m.Value is "127.0.0.1" or "0.0.0.0" ? m.Value : "<address>");
            foreach (var d in names)
            {
                text = d.Replace(text, "<domain>");
            }

            foreach (var pc in pcs)
            {
                text = pc.Replace(text, "<pc>");
            }

            return person?.Replace(text, "<user>") ?? text;
        };
    }

    /// <summary>A user name this long or longer is blanked wherever it stands; a shorter one in paths only.</summary>
    public const int WholeWordUser = 5;

    // the folder name may hold spaces when the path goes on after it; never the characters Windows refuses in a user name
    [GeneratedRegex(@"(?i)\b([a-z]:[\\/]+users[\\/]+)(?:[^\\/""'\r\n:;|=,+*?<>\[\]]+(?=[\\/])|[^\\/""'\s:;|=,+*?<>\[\]]+)")]
    private static partial Regex ProfilePath();

    [GeneratedRegex(@"[\w.+-]+@[\w-]+(?:\.[\w-]+)+")]
    private static partial Regex Email();

    // candidates only: what IPAddress.TryParse takes as IPv6 is blanked, so times (14:52:53) and MAC addresses stay
    [GeneratedRegex(@"(?i)(?<![\w:.])(?:[0-9a-f]{0,4}:){2,7}[0-9a-f.]*(?:%\w+)?(?![\w:])")]
    private static partial Regex Ipv6();

    [GeneratedRegex(@"\b(?:25[0-5]|2[0-4]\d|1?\d?\d)(?:\.(?:25[0-5]|2[0-4]\d|1?\d?\d)){3}\b")]
    private static partial Regex Ipv4();

    private const string Readme = """
        GlassLink diagnostics

        status.json   what the status page showed when this was saved (displays, DUs, sim, advice)
        config.json   the DMC's configuration
        system.txt    Windows, .NET, the graphics adapters, the screens, how the DMC runs
        logs/         the DMC's logs of the last three days (and crash.log if there is one)

        The user's name, the computer's name, network names, addresses and e-mail addresses are replaced with <user>,
        <pc>, <domain>, <address> and <email>. Read it before you share it: nothing here was sent anywhere.
        """;

    private static string SystemFacts(DmcRuntime dmc)
    {
        var s = new StringBuilder();
        s.AppendLine($"GlassLink DMC {dmc.Version} ({dmc.Build}), firmware offered {dmc.FirmwareVersion}, {(DmcRuntime.Installed ? "installed" : "run from a checkout")}");
        s.AppendLine($"Windows: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        s.AppendLine($".NET: {RuntimeInformation.FrameworkDescription}");
        s.AppendLine($"Logical CPUs: {Environment.ProcessorCount}; DMC priority {dmc.Process.Priority}, CPUs [{string.Join(",", dmc.Process.Affinity)}] ({dmc.Process.Why})");
        if (OperatingSystem.IsWindows())
        {
            s.AppendLine("CPU layout: " + string.Join("; ", GlassLink.Core.Platform.CpuChoice.Read().Select(c =>
                $"[{string.Join(",", c.Logical)}] class {c.EfficiencyClass} L3 #{c.Cache} {c.CacheSize / 1048576} MB")));
        }
        using (var me = System.Diagnostics.Process.GetCurrentProcess())
        {
            s.AppendLine($"DMC: up {DateTime.UtcNow - dmc.Started:d\\.hh\\:mm\\:ss}, {me.WorkingSet64 / (1024 * 1024)} MB, {me.TotalProcessorTime.TotalSeconds:0} s CPU");
        }

        foreach (var adapter in GraphicsAdapters.Describe())
        {
            s.AppendLine($"Graphics: {adapter}");
        }

        foreach (var m in WindowFinder.Monitors())
        {
            s.AppendLine($"Screen: {m.Width}x{m.Height} at {m.Left},{m.Top}");
        }

        s.AppendLine($"SimConnect.dll: {(SimConnectClient.LibraryFound ? "found" : "not found")}; MSFS connected: {dmc.Sim.Connected}; X-Plane: {dmc.XPlane}");
        s.AppendLine($"Status window (WebView2): {(StatusWindow.Available ? "available" : "not available")}");
        return s.ToString();
    }

    private static IEnumerable<string> RecentLogs(string folder, int count) =>
        Directory.Exists(folder) ? Directory.GetFiles(folder, "dmc-*.log").OrderDescending().Take(count).Order() : [];

    /// <summary>The end of a log (at most 2 MB), read while the DMC may be writing to it.</summary>
    private static string Tail(string file, int max = 2 * 1024 * 1024)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > max)
        {
            stream.Seek(-max, SeekOrigin.End);
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static IEnumerable<string> DnsSuffixes() =>
        NetworkInterface.GetAllNetworkInterfaces().Select(n => n.GetIPProperties().DnsSuffix).Append(IPGlobalProperties.GetIPGlobalProperties().DomainName);
}
