using System.Diagnostics;
using System.Text.Json.Nodes;
using GlassLink.Capture;
using GlassLink.Capture.Windows;
using GlassLink.Core.Config;
using GlassLink.Core.Du;
using GlassLink.Core.Platform;
using GlassLink.Sim;

namespace GlassLink.Dmc;

/// <summary>Everything the DMC consists of, wired together: configuration, displays, DUs, the sim link, advice.</summary>
public sealed class DmcRuntime : IDisposable
{
    private readonly object _logGate = new();

    public DmcRuntime(string configPath)
    {
        ConfigPath = Path.GetFullPath(configPath);
        Root = Path.GetDirectoryName(ConfigPath)!;
        Version = ReadText("VERSION") ?? "0.0.0";
        FirmwareVersion = ReadText("FIRMWARE_VERSION") ?? Version;
        Build = ReadText("BUILD") ?? GitDescribe(Root);        // a released copy carries its build id in a file; a checkout asks git
        Config = ConfigFile.Load(ConfigPath);

        WindowFinder.SetDpiAware();
        Process = TuneProcess();
        Sim = new SimConnectClient(log: Log);
        Camera = new SimCamera(Sim);
        Brightness = new BrightnessLink(Config, Sim, Camera);
        XPlane = new XPlaneClient(Log);
        MsfsSim = new MsfsSim(Sim, Camera, Brightness, Config, () => Auto);
        XPlaneSim = new XPlaneSim(XPlane, Config, () => XPlaneAuto);
        Displays = new DisplayRegistry(Config, name => Dus?.IsShown(name) == true, Log)
        {
            Alternative = name => ActiveSim.Rule(name),          // the same display names find the X-Plane aircraft's pop-outs
        };
        Dus = DuManager.ForWinUsb(Config, Displays.Slot, Log);
        Dus.BandFactory = (name, width, height, parts) => new BandComposer(name, width, height, parts);
        Dus.SimBrightness = display => BrightnessEnabled ? ActiveSim.Brightness(display) : null;
        Dus.SimDuDark = display => ActiveSim.DuDark(display);        // an integrated DU's panel power (usb-protocol.md 6a)
        // The size of the picture a display really publishes (after max_size); its configured client_size before the
        // first frame (#27).
        Dus.DisplaySize = display => Displays.Slot(display) is { Width: > 0, Height: > 0 } slot ? (slot.Width, slot.Height)
            : Config.Read<(int, int)?>(root => ((root["displays"] as JsonObject)?[display] as JsonObject)?["client_size"].Pair());
        Displays.Removed = Dus.DisplayRemoved;
        Learner = new Learner(Config, Camera, Log) { PauseAuto = paused => { if (Auto is not null) { Auto.Paused = paused; } } };
        Advisor = new Advisor();
        Updater = new Updater(Version, Config, Log);
        Boards = new BoardSetup(this);
    }

    public string ConfigPath { get; }

    public string Root { get; }

    public string Version { get; }

    public string FirmwareVersion { get; }

    public string Build { get; }

    public ConfigFile Config { get; }

    public (string Priority, int[] Affinity, string Why) Process { get; }

    public SimConnectClient Sim { get; }

    public SimCamera Camera { get; }

    public BrightnessLink Brightness { get; }

    public DisplayRegistry Displays { get; }

    public DuManager Dus { get; }

    public AutoPopout? Auto { get; private set; }

    public XPlaneClient XPlane { get; }

    public XPlanePopout? XPlaneAuto { get; private set; }

    public MsfsSim MsfsSim { get; }

    public XPlaneSim XPlaneSim { get; }

    /// <summary>The sim that runs: X-Plane while X-Plane answers, else MSFS (which also stands for "no sim yet").</summary>
    public ISimulator ActiveSim => XPlane.Connected ? XPlaneSim : MsfsSim;

    /// <summary>The automatic pop-out of the sim that runs.</summary>
    public AutoPopoutState? PopoutState => ActiveSim.PopoutState;

    /// <summary>Closes a display's pop-out so it is popped out afresh, the way the window's own sim allows (X-Plane would
    /// take a close message to the window as "quit X-Plane"). False if it could not be closed.</summary>
    public bool ClosePopout(string name, WindowInfo window)
    {
        ISimulator sim = string.Equals(window.Process, XPlaneClient.Process, StringComparison.OrdinalIgnoreCase) ? XPlaneSim : MsfsSim;
        if (!sim.ClosePopout(name, window))
        {
            return false;
        }

        RetryPopout(name);
        return true;
    }

    /// <summary>Forget earlier failed pop-outs (one display, or all) and try again, in whichever sim runs.</summary>
    public void RetryPopout(string? name = null)
    {
        Auto?.Retry(name);
        XPlaneAuto?.Retry(name);
    }

    public Learner Learner { get; }

    public Advisor Advisor { get; }

    public Updater Updater { get; }

    /// <summary>"Set up a new board": GlassLink's own flasher on a NANO's USB-C port.</summary>
    public BoardSetup Boards { get; }

    public DateTime Started { get; } = DateTime.UtcNow;

    public bool BrightnessEnabled => Config.Read(root => (root["brightness"] as JsonObject)?["enabled"] is not { } e || e.GetValueKind() != System.Text.Json.JsonValueKind.False);

    /// <summary>The DU firmware image to install: an installed copy's own; in a checkout the one named in the
    /// configuration, else the one built in this checkout, else one next to GlassLink.exe.</summary>
    /// <remarks>An installed copy takes only the image installed with it: its configuration folder can be written by any
    /// program the user runs, the install folder cannot (SECURITY.md). A checkout takes its own build, or firmware.image.</remarks>
    public string FirmwareImagePath => FirmwareImagePathFor(null);

    /// <summary>The image for a DU's chip: an ESP32-P4 v3.x has its own (glasslink_du-p4v3.bin next to the other; in a
    /// checkout firmware/build-p4v3 or firmware.image_p4v3), as v1.x and v3.x chips cannot run the same binary (#82).
    /// A DU that does not report its chip has a v1.x one.</summary>
    public string FirmwareImagePathFor(int? chipRevision)
    {
        var v3 = chipRevision >= 300;
        var shipped = Path.Combine(AppContext.BaseDirectory, "firmware", v3 ? "glasslink_du-p4v3.bin" : "glasslink_du.bin");
        if (Installed)
        {
            return shipped;
        }

        var built = Path.Combine(Root, "firmware", v3 ? "build-p4v3" : "build", "glasslink_du.bin");
        return Config.Read(root => (root["firmware"] as JsonObject)?[v3 ? "image_p4v3" : "image"].Text())
               ?? new[] { built, shipped }.FirstOrDefault(File.Exists) ?? built;
    }

    /// <summary>What "Set up a new board" writes for a chip family: the flash set (flash_args and its files) shipped
    /// in firmware\flash\v1 or \p4v3 of an installed copy (or of the release zip, unpacked); in a checkout its firmware
    /// build folder, when it has one.</summary>
    public string FlashSetFolderFor(int chipRevision)
    {
        var v3 = chipRevision >= 300;
        return FlashSetFolder(Installed, Path.Combine(AppContext.BaseDirectory, "firmware", "flash", v3 ? "p4v3" : "v1"),
            Path.Combine(Root, "firmware", v3 ? "build-p4v3" : "build"));
    }

    /// <summary>The shipped flash set for an installed copy, and for any copy without a build of its own.</summary>
    public static string FlashSetFolder(bool installed, string shipped, string built) =>
        installed || !File.Exists(Path.Combine(built, "flash_args")) && File.Exists(Path.Combine(shipped, "flash_args")) ? shipped : built;

    /// <summary>Installed by the setup program (its uninstaller is next to GlassLink.exe), not run from a checkout.</summary>
    public static bool Installed => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    public void Start()
    {
        Log($"GlassLink DMC {Version} ({Build}), configuration {ConfigPath}");
        Sim.Start();
        XPlane.Start();
        Displays.StartAll();
        Dus.Start();
        Updater.Start();
        // always made: "popout.auto" is a switch that takes effect at once (tray menu, Setup tab), and "Pop out missing
        // displays now" works while it is off
        Auto = new AutoPopout(Config, Camera, Displays.MissingSimDisplays, Log);
        XPlaneAuto = new XPlanePopout(XPlane, Displays.MissingDisplays, Log, enabled: () => AutoPopoutOn,
            profiles: path => XPlaneProfiles.Select(Config.Snapshot(), path));       // built-in and config.json's
    }

    /// <summary>Pop out missing displays by itself ("popout.auto").</summary>
    public bool AutoPopoutOn => Config.Read(root => PopoutSettings.From(root).Auto);

    /// <summary>Switches the automatic pop-out on or off; a countdown that runs is called off.</summary>
    public void SetAutoPopout(bool on)
    {
        Config.Update(root => ConfigFile.Section(root, "popout")["auto"] = on);
        Log($"automatic pop-out {(on ? "on" : "off")}");
    }

    public void Log(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss} {message}";
        Console.WriteLine(line);
        try
        {
            lock (_logGate)                                  // also to a file: a tray program has no console
            {
                Directory.CreateDirectory(Path.Combine(Root, "logs"));
                File.AppendAllText(Path.Combine(Root, "logs", $"dmc-{DateTime.Now:yyyy-MM-dd}.log"), line + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Carries out a command from the status page. Returns false if the DU is not connected.</summary>
    public bool Command(string serial, string command, int arg)
    {
        if (Dus.Connection(serial) is not { Alive: true } du)
        {
            return false;
        }

        switch (command)
        {
            case "ident":
                du.Ident(Dus.Settings(serial).Label, arg);
                break;
            case "ping":
                du.Ping();
                break;
            case "update":
                if (du.Ota.State == OtaState.Running)
                {
                    throw new DisplayException("an update is already running on this DU");
                }

                try
                {
                    var chip = du.Info?.ChipRevision;
                    var image = Firmware.Load(FirmwareImagePathFor(chip));
                    if (!image.Fits(chip))
                    {
                        // the DU's bootloader would refuse it after the transfer, and keep its old firmware
                        throw new DisplayException($"this DU's chip is ESP32-P4 {Firmware.ChipName(chip ?? 100)}, the image ({Path.GetFileName(image.Path)}) is for {image.ChipRange} only");
                    }

                    if (du.Info?.SignedUpdates == true && !image.Signed)
                    {
                        // the DU would refuse it at the end of the transfer: said before, and how to go on instead
                        throw new DisplayException("this DU runs released firmware, which installs only images signed for GlassLink releases; "
                            + "this one is not signed (a development build): flash it over the DU's USB-C port (firmware/README.md)");
                    }

                    du.BeginUpdate(image.Data);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    throw new DisplayException(ex.Message);          // a missing or locked image: said, not a bare 500 (DMC-8)
                }

                break;
            case "reboot":
                du.Reboot();
                break;
            case "info":
                du.AskInfo();
                break;
            default:
                throw new DisplayException($"unknown command '{command}'");
        }

        return true;
    }

    private bool _disposed;

    /// <summary>The longest a stop waits for a board being written (a whole flash set takes well under a minute).</summary>
    public static readonly TimeSpan BoardWriteLimit = TimeSpan.FromMinutes(2);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Log("stopping");
        if (Boards.Installing)
        {
            Log("stopping: waiting for the board being set up to be written completely");
        }

        if (!Boards.WaitIdle(BoardWriteLimit))                // a half-written board would not start (review DMC-7)
        {
            Log("stopping: the board was not done in time: set it up again");
        }

        Learner.CancelAndWait();                             // a Learn in progress brings the user's view back first (#39)
        Auto?.Dispose();                                     // and a running pop-out stops after its current display
        XPlaneAuto?.Dispose();
        Dus.Dispose();                                       // the panels fall back to NOT ASSIGNED
        Displays.Dispose();                                  // capture sessions are closed one by one, never killed
        Sim.Dispose();
        XPlane.Dispose();
        Updater.Dispose();
    }

    /// <summary>Runs <paramref name="work"/> on another thread and waits for it at most <paramref name="limit"/>: for the
    /// crash path, where the crashing thread may hold a lock the work needs. False if it failed or did not finish.</summary>
    public static bool Within(Action work, TimeSpan limit)
    {
        try
        {
            return Task.Run(work).Wait(limit);
        }
        catch (AggregateException)
        {
            return false;
        }
    }

    private string? ReadText(string name)
    {
        // an installed copy: only its install folder (VERSION decides what the DUs are offered, see FirmwareImagePath)
        foreach (var folder in Installed ? [AppContext.BaseDirectory] : new[] { Root, AppContext.BaseDirectory })
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path))
            {
                return File.ReadAllText(path).Trim();
            }
        }

        return null;
    }

    private static string GitDescribe(string folder)
    {
        try
        {
            using var git = System.Diagnostics.Process.Start(new ProcessStartInfo("git", "describe --always --dirty --abbrev=7 --exclude *")
            {
                WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            });
            var text = git?.StandardOutput.ReadToEnd().Trim() ?? "";
            git?.WaitForExit(3000);
            return text;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return "";
        }
    }

    /// <summary>The web server's port from the "server" section: 8765 unless it holds a usable port number (a hand-edited
    /// "8766" in quotes or a 0 must not stop the DMC from starting).</summary>
    public static int PortFrom(JsonNode? server) =>
        server?["port"].Number(8765) is var p && p is >= 1 and <= 65535 ? (int)p : 8765;

    /// <summary>Keep out of the simulator's way: below-normal priority, and the CPUs <see cref="CpuChoice.Auto"/> picks by
    /// the CPU's layout ("process" section of the configuration: priority, affinity "auto" | [cpus] | []).</summary>
    private (string, int[], string) TuneProcess()
    {
        var section = Config.Read(root => root["process"]?.DeepClone() as JsonObject);
        var priority = section?["priority"].Text() ?? "below_normal";
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        // every CPU of group 0, not only those this process may use now (ProcessorCount counts those: review CORE-9)
        var count = Math.Min(64, Math.Max(Environment.ProcessorCount, CpuChoice.Read().SelectMany(c => c.Logical).DefaultIfEmpty(-1).Max() + 1));
        var (cpus, why) = section?["affinity"] switch
        {
            JsonArray { Count: 0 } => ([], "all CPUs"),
            JsonArray list => (list.Select(n => (int)n.Number(-1)).Where(n => n >= 0 && n < count).ToArray(), "set in config.json"),
            JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String && v.GetValue<string>() != "auto" => ([], "all CPUs"),
            _ => CpuChoice.Auto(CpuChoice.Read()) is var auto ? (auto.Cpus, auto.Why) : ([], ""),
        };
        if (Apply(me, priority, cpus) is { } refused)
        {
            Log($"the DMC's priority and CPUs could not be set: {refused}");
            return ("as started", [], $"not set: {refused}");
        }

        return (priority, cpus, why);
    }

    /// <summary>Sets a process's priority and CPUs; null when done, else why Windows refused. A job object or a policy may
    /// keep a process from choosing: it then runs as it was started instead of not starting at all (review DMC-12).</summary>
    public static string? Apply(Process process, string priority, int[] cpus)
    {
        try
        {
            process.PriorityClass = priority switch
            {
                "normal" => ProcessPriorityClass.Normal,
                "idle" => ProcessPriorityClass.Idle,
                _ => ProcessPriorityClass.BelowNormal,
            };
            if (cpus.Length > 0)
            {
                process.ProcessorAffinity = (nint)cpus.Aggregate(0L, (mask, cpu) => mask | (1L << cpu));
            }

            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }
}
