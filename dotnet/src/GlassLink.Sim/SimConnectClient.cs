using System.Runtime.InteropServices;
using System.Text;

namespace GlassLink.Sim;

/// <summary>A value in the sim that is kept up to date: a simulation variable or an aircraft's local variable ("L:NAME").</summary>
public sealed class SimVariable
{
    internal SimVariable(uint id, string name, string unit, bool text)
    {
        (Id, Name, Unit, IsText) = (id, name, unit, text);
    }

    internal uint Id { get; }

    public string Name { get; }

    public string Unit { get; }

    public bool IsText { get; }

    /// <summary>The last value the sim sent; null until the first one arrives (and again after the sim went away).</summary>
    public double? Value { get; internal set; }

    public string? Text { get; internal set; }
}

/// <summary>
/// The native SimConnect client, straight on SimConnect.dll: no WASM module, no gateway, nothing to install in the
/// sim. Variables are registered once and the sim pushes every change; MSFS 2024 takes aircraft L:vars as ordinary
/// variable names ("L:N_DISPLAY_BRIGHTNESS_CO"). One thread owns the connection, waits for the sim to appear,
/// reconnects when it went away, and re-registers everything.
/// </summary>
public sealed class SimConnectClient : IDisposable
{
    private readonly string _appName;
    private readonly Action<string>? _log;
    private readonly List<SimVariable> _variables = [];
    private readonly object _gate = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private nint _handle;
    private int _registered;
    private volatile bool _connected;
    private long _lastMessage, _lastProcessCheck;

    /// <summary>SimConnect.dll is looked for next to GlassLink.exe first (a checkout or a release that ships it), then in
    /// an installed MSFS SDK (its setup sets MSFS2024_SDK or MSFS_SDK), so a copy does not have to be distributed (#58).</summary>
    static SimConnectClient() => NativeLibrary.SetDllImportResolver(typeof(SimConnectClient).Assembly, (name, assembly, path) =>
    {
        if (!name.StartsWith("SimConnect", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        foreach (var candidate in SimConnectCandidates())
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
            {
                return handle;
            }
        }

        return 0;                                            // the default search, then DllNotFoundException: "SimConnect not available"
    });

    /// <summary>Whether SimConnect.dll can be found at all: GlassLink does not ship it (#58), and without it the status
    /// page must say so instead of waiting for a sim that could never be reached.</summary>
    public static bool LibraryFound => SimConnectCandidates().Any(File.Exists) || NativeLibrary.TryLoad("SimConnect.dll", out _);

    /// <summary>What the status page says when <see cref="LibraryFound"/> is false.</summary>
    public const string LibraryMissing = @"SimConnect.dll not found: install the MSFS SDK or copy SimConnect.dll to %LOCALAPPDATA%\GlassLink";

    public static IEnumerable<string> SimConnectCandidates()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "SimConnect.dll");
        // where the DMC keeps its own files (config.json): a copy the user put there survives reinstalls and updates
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassLink", "SimConnect.dll");
        foreach (var variable in new[] { "MSFS2024_SDK", "MSFS_SDK" })
        {
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } sdk)
            {
                yield return Path.Combine(sdk, "SimConnect SDK", "lib", "SimConnect.dll");
            }
        }
    }

    public SimConnectClient(string appName = "GlassLink DMC", Action<string>? log = null)
    {
        (_appName, _log) = (appName, log);
        _thread = new Thread(Run) { IsBackground = true, Name = "simconnect" };
    }

    public bool Connected => _connected;

    /// <summary>Frames the sim renders per second (its own count, before any frame generation).</summary>
    public double? SimFps { get; private set; }

    /// <summary>The sim's pause state ("Pause_EX1": 0 running, 1 full pause, 2 pause with sound, 4 active pause, 8 sim
    /// pause), as last reported; 0 until the first change. While the sim is paused it sends no variable data at all, so
    /// the variables keep their last values (measured 11 Oct 2026 with the Esc menu open: camera state still "cockpit").</summary>
    public uint PauseState { get; private set; }

    public void Start() => _thread.Start();

    /// <summary>Registers a numeric variable, e.g. ("COCKPIT CAMERA ZOOM", "Percent") or ("L:N_DISPLAY_BRIGHTNESS_CO", "Number").
    /// Asking for the same one again returns the same object.</summary>
    public SimVariable Number(string name, string unit = "Number") => Register(name, unit, text: false);

    public SimVariable Text(string name) => Register(name, "", text: true);

    /// <summary>Writes a settable variable. Returns false while the sim is not connected.</summary>
    public bool Set(SimVariable variable, double value)
    {
        lock (_gate)
        {
            if (!_connected || variable.IsText)
            {
                return false;
            }

            return Native.SimConnect_SetDataOnSimObject(_handle, variable.Id, 0, 0, 0, sizeof(double), ref value) == 0;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _signal.Set();
        if (_thread.IsAlive && !_thread.Join(2000))
        {
            return;                                          // still inside SimConnect_Open: the handles must stay valid for it
        }

        _signal.Dispose();
        _stop.Dispose();
    }

    private SimVariable Register(string name, string unit, bool text)
    {
        lock (_gate)
        {
            if (_variables.FirstOrDefault(v => v.Name == name && v.Unit == unit) is { } known)
            {
                return known;
            }

            var variable = new SimVariable((uint)_variables.Count + 1, name, unit, text);
            _variables.Add(variable);
            _signal.Set();                                   // the connection thread registers it with the sim
            return variable;
        }
    }

    private void Run()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (!_connected)
                {
                    if (Native.SimConnect_Open(out _handle, _appName, 0, 0, _signal.SafeWaitHandle.DangerousGetHandle(), 0) != 0)
                    {
                        _stop.Token.WaitHandle.WaitOne(3000);            // the sim is not running: look again in a while
                        continue;
                    }

                    lock (_gate)
                    {
                        _connected = true;
                        _registered = 0;
                        _lastMessage = Environment.TickCount64;
                        Native.SimConnect_SubscribeToSystemEvent(_handle, 1, "Frame");     // under the lock like every call (#43)
                        Native.SimConnect_SubscribeToSystemEvent(_handle, 2, "Pause_EX1");
                    }

                    _log?.Invoke("SimConnect: connected");
                    _lastError = null;
                }

                RegisterPending();
                Pump();
                if (SimGone())
                {
                    _log?.Invoke("SimConnect: the sim has gone without closing the connection (crashed or ended); waiting for it again");
                    Disconnect();
                    continue;
                }

                _signal.WaitOne(250);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)       // this thread must never take the DMC down (#43)
            {
                var (line, waitMs) = OnError(ex);
                if (line != _lastError)                                       // once, not every few seconds (review SIM-4)
                {
                    _log?.Invoke(line);
                    _lastError = line;
                }

                Disconnect();
                _stop.Token.WaitHandle.WaitOne(waitMs);
            }
        }

        Disconnect();
    }

    private string? _lastError;

    /// <summary>What a failed connection attempt says and how long until the next. Without SimConnect.dll (a source
    /// checkout without the MSFS SDK) nothing changes by itself soon: once a minute.</summary>
    public static (string Line, int WaitMs) OnError(Exception ex) => ex is DllNotFoundException or BadImageFormatException
        ? ($"SimConnect: SimConnect.dll could not be loaded ({ex.Message}); MSFS stays without data, looked for again every minute", 60_000)
        : ($"SimConnect: {ex.GetType().Name}: {ex.Message}", 3000);

    /// <summary>A sim that crashes or is ended sends no quit message, and reading from its connection then looks the same
    /// as "nothing new": the values would stay as they were and no new connection would ever be made (#72). The sim
    /// sends a frame event every frame, so after a few quiet seconds the sim's process is looked for (at most every two
    /// seconds, as a long loading screen can be quiet too); when it is gone the connection is.</summary>
    private bool SimGone()
    {
        var now = Environment.TickCount64;
        if (!_connected || now - _lastMessage < 5000 || now - _lastProcessCheck < 2000)
        {
            return false;
        }

        _lastProcessCheck = now;
        foreach (var name in SimProcesses)
        {
            var processes = System.Diagnostics.Process.GetProcessesByName(name);
            var there = processes.Length > 0;
            foreach (var p in processes)
            {
                p.Dispose();
            }

            if (there)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The processes a SimConnect server runs in: MSFS 2024 and MSFS 2020 (Store and Steam alike).</summary>
    private static readonly string[] SimProcesses = ["FlightSimulator2024", "FlightSimulator"];

    private void RegisterPending()
    {
        lock (_gate)
        {
            if (_registered == 0)
            {
                _sent.Clear();                               // packet ids belong to one connection
            }

            for (; _registered < _variables.Count; _registered++)
            {
                var v = _variables[_registered];
                Native.SimConnect_AddToDataDefinition(_handle, v.Id, v.Name, v.IsText ? null : v.Unit, v.IsText ? Native.STRING256 : Native.FLOAT64, 0, uint.MaxValue);
                Remember(v.Name);
                Native.SimConnect_RequestDataOnSimObject(_handle, v.Id, v.Id, 0, v.IsText ? Native.PERIOD_SECOND : Native.PERIOD_SIM_FRAME, Native.FLAG_CHANGED, 0, 0, 0);
                Remember(v.Name);
            }
        }
    }

    /// <summary>Which variable a packet was for, so a refusal from the sim can name it (under _gate).</summary>
    private void Remember(string variable)
    {
        if (Native.SimConnect_GetLastSentPacketID(_handle, out var sendId) == 0)
        {
            _sent[sendId] = variable;
        }
    }

    private readonly Dictionary<uint, string> _sent = [];
    private readonly HashSet<string> _refusals = [];

    /// <summary>A request the sim refused (a misspelt variable, one this aircraft does not have): logged once per variable
    /// and kind, instead of the variable silently never getting a value (review C10).</summary>
    private void Refused(uint exception, uint sendId)
    {
        string what;
        lock (_gate)
        {
            what = _sent.GetValueOrDefault(sendId) ?? $"packet {sendId}";
            if (!_refusals.Add($"{exception}|{what}"))
            {
                return;
            }
        }

        _log?.Invoke($"SimConnect refused '{what}' (SIMCONNECT_EXCEPTION {exception}): it stays without a value");
    }

    private unsafe void Pump()
    {
        while (NextDispatch(out var data, out var size))
        {
            _lastMessage = Environment.TickCount64;
            var header = (uint*)data;
            switch (header[2])
            {
                case Native.RECV_SIMOBJECT_DATA when size >= 40:
                    var request = header[3];
                    SimVariable? v;
                    lock (_gate)
                    {
                        v = request >= 1 && request <= _variables.Count ? _variables[(int)request - 1] : null;
                    }

                    if (v is { IsText: true })
                    {
                        var bytes = new ReadOnlySpan<byte>((byte*)data + 40, (int)Math.Min(256, size - 40));
                        var end = bytes.IndexOf((byte)0);
                        v.Text = Encoding.UTF8.GetString(end >= 0 ? bytes[..end] : bytes);
                    }
                    else if (v is not null && size >= 48)
                    {
                        v.Value = *(double*)((byte*)data + 40);
                    }

                    break;
                case Native.RECV_EXCEPTION when size >= 24:
                    Refused(header[3], header[4]);
                    break;
                case Native.RECV_EVENT_FRAME when size >= 28:
                    SimFps = *(float*)((byte*)data + 24);
                    break;
                case Native.RECV_EVENT when size >= 24 && header[4] == 2:          // group, event id, data
                    PauseState = header[5];
                    break;
                case Native.RECV_QUIT:
                    _log?.Invoke("SimConnect: the sim closed the connection");
                    Disconnect();
                    return;
            }
        }
    }

    /// <summary>SimConnect is not thread-safe per handle: never inside the sim library at the same time as Set.</summary>
    private bool NextDispatch(out nint data, out uint size)
    {
        lock (_gate)
        {
            if (!_connected)
            {
                (data, size) = (0, 0);
                return false;
            }

            return Native.SimConnect_GetNextDispatch(_handle, out data, out size) == 0 && size >= 12;
        }
    }

    private void Disconnect()
    {
        lock (_gate)
        {
            if (_connected)
            {
                _connected = false;
                Native.SimConnect_Close(_handle);
                _handle = 0;
                SimFps = null;
                PauseState = 0;
                foreach (var v in _variables)
                {
                    (v.Value, v.Text) = (null, null);        // stale values must not look like live ones
                }
            }
        }
    }

    private static class Native
    {
        public const uint FLOAT64 = 4, STRING256 = 9, PERIOD_SIM_FRAME = 3, PERIOD_SECOND = 4, FLAG_CHANGED = 1;
        public const uint RECV_EXCEPTION = 1, RECV_QUIT = 3, RECV_EVENT = 4, RECV_EVENT_FRAME = 7, RECV_SIMOBJECT_DATA = 8;

        [DllImport("SimConnect.dll")]
        public static extern int SimConnect_GetLastSentPacketID(nint handle, out uint sendId);

        [DllImport("SimConnect.dll", CharSet = CharSet.Ansi)]
        public static extern int SimConnect_Open(out nint handle, string name, nint hwnd, uint userEvent, nint eventHandle, uint configIndex);

        [DllImport("SimConnect.dll")]
        public static extern int SimConnect_Close(nint handle);

        [DllImport("SimConnect.dll", CharSet = CharSet.Ansi)]
        public static extern int SimConnect_AddToDataDefinition(nint handle, uint defineId, string datumName, string? unitsName, uint datumType, float epsilon, uint datumId);

        [DllImport("SimConnect.dll")]
        public static extern int SimConnect_RequestDataOnSimObject(nint handle, uint requestId, uint defineId, uint objectId, uint period, uint flags, uint origin, uint interval, uint limit);

        [DllImport("SimConnect.dll")]
        public static extern int SimConnect_SetDataOnSimObject(nint handle, uint defineId, uint objectId, uint flags, uint arrayCount, uint unitSize, ref double data);

        [DllImport("SimConnect.dll")]
        public static extern int SimConnect_GetNextDispatch(nint handle, out nint data, out uint size);

        [DllImport("SimConnect.dll", CharSet = CharSet.Ansi)]
        public static extern int SimConnect_SubscribeToSystemEvent(nint handle, uint eventId, string eventName);
    }
}
