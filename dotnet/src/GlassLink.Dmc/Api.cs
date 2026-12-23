using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GlassLink.Capture;
using GlassLink.Capture.Windows;
using GlassLink.Core.Config;
using GlassLink.Core.Du;
using GlassLink.Sim;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace GlassLink.Dmc;

/// <summary>
/// The HTTP API the status page and the viewer (web/) use, and scripts in tools/.
/// </summary>
public static partial class Api
{
    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{8,64}$")]
    private static partial System.Text.RegularExpressions.Regex SerialPattern();

    public static void Map(WebApplication app, DmcRuntime dmc, Action shutdown)
    {
        var statics = Path.Combine(AppContext.BaseDirectory, "static");
        IResult Page(string file) => Results.File(Path.Combine(statics, file), "text/html; charset=utf-8");

        app.MapGet("/", () => Page("admin.html"));
        // The page's typeface (Inter, the DU's too, #81), from here and not from the internet: the cockpit PC may be offline.
        app.MapGet("/fonts/inter.woff2", () => Results.File(Path.Combine(statics, "fonts", "inter.woff2"), "font/woff2"));
        app.MapGet("/view/{name}", (string name) => dmc.Displays.Get(name) is null ? Results.NotFound() : Page("viewer.html"));
        app.MapGet("/status", () => Json(Status(dmc)));
        // "Set up a new board" over a NANO's USB-C port: only ports of NANOs (their CH343 bridge), never another device
        app.MapGet("/boards", () => Json(dmc.Boards.ToJson()));
        app.MapPost("/boards/{port}/{action}", (string port, string action) =>
            action is not ("identify" or "install") ? Plain(404, "identify or install")
            : !Core.Flash.BoardPorts.IsBoard(port) ? Plain(400, $"{port} is not an ESP32-P4-NANO's serial port")
            : dmc.Boards.Start(port, action == "install") ? Json(dmc.Boards.ToJson())
            : Plain(409, "a board is being set up already: wait for it"));
        // logs and the configuration: for this PC only, even where the status page is open to the LAN
        app.MapGet("/diagnostics", (HttpContext http) => RequestGuard.FromThisPc(http.Connection.RemoteIpAddress)
            ? Results.File(Diagnostics.Build(dmc), "application/zip", Diagnostics.FileName)
            : Plain(403, "the diagnostics hold the logs and the configuration: save them on the sim PC itself"));

        // -- pictures ----------------------------------------------------------------------------------
        app.MapGet("/snapshot/{file}", (string file) =>
            dmc.Displays.Slot(Path.GetFileNameWithoutExtension(file))?.Latest is { Jpeg.IsEmpty: false } frame ? Results.Bytes(frame.Jpeg.ToArray(), "image/jpeg") : Results.NotFound());
        app.MapGet("/stream/{name}", (string name, HttpContext http) => Mjpeg(dmc, name, http));
        app.Map("/ws/{name}", (string name, HttpContext http) => Viewer(dmc, name, http));

        // -- display units -------------------------------------------------------------------------------
        app.MapGet("/modules", () => Json(new JsonObject { ["modules"] = Modules(dmc), ["displays"] = new JsonArray([.. dmc.Displays.All.Select(e => (JsonNode)e.Name)]) }));
        app.MapPost("/modules/{serial}", async (string serial, HttpRequest request) => await Guarded(async () =>
        {
            // Only DUs that exist: connected now, or already in the configuration (#4).
            serial = serial.ToLowerInvariant();
            if (!SerialPattern().IsMatch(serial))
            {
                return Plain(400, "a DU serial is 8 to 64 hexadecimal characters");
            }

            if (dmc.Dus.Connection(serial) is null && !dmc.Config.Read(root => (root["modules"] as JsonObject)?.ContainsKey(serial) == true))
            {
                return Plain(404, $"no DU with serial {serial}");
            }

            var body = await Body(request);
            var label = Str(body["label"]);
            if (label is not null)
            {
                label = new string([.. label.Where(c => !char.IsControl(c))]).Trim();
                if (label.Length > 32)
                {
                    return Plain(400, "a DU label is at most 32 characters");
                }
            }

            if (Str(body["display"]) is { Length: > 0 } wanted && dmc.Displays.Get(wanted) is null)
            {
                return Plain(400, $"unknown display '{wanted}'");
            }

            if (body.ContainsKey("display") || body.ContainsKey("brightness") || body.ContainsKey("label"))
            {
                dmc.Dus.Assign(serial, Str(body["display"]), label, body["brightness"] is { } b && b.GetValueKind() == JsonValueKind.Number ? (int)b.AsDouble() : null);
            }

            if (body.ContainsKey("screen"))
            {
                dmc.Dus.SetScreen(serial, body["screen"] is { } sc && sc.GetValueKind() == JsonValueKind.Number ? (int)sc.AsDouble() : null);
            }

            if (body.ContainsKey("tiles"))
            {
                var tiles = (body["tiles"] as JsonObject)?.Select(kv => (kv.Key,
                    (kv.Value as JsonObject)?["x"] is { } x && x.GetValueKind() == JsonValueKind.Number ? (int)x.AsDouble() : 0,
                    (kv.Value as JsonObject)?["y"] is { } y && y.GetValueKind() == JsonValueKind.Number ? (int)y.AsDouble() : 0)).ToList();
                if (tiles is not null && tiles.Any(t => dmc.Displays.Slot(t.Key) is null))
                {
                    return Plain(400, "unknown display in the tiles");
                }

                if (tiles is { Count: > DuManager.MaxTiles })
                {
                    return Plain(400, $"a DU shows at most {DuManager.MaxTiles} displays");
                }

                dmc.Dus.SetTiles(serial, tiles);
            }

            if (body["cards"] is { } cards && cards.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            {
                dmc.Dus.ShowCards(serial, cards.GetValue<bool>());
            }

            if (Str(body["command"]) is { Length: > 0 } command && !dmc.Command(serial, command, body["arg"] is { } a && a.GetValueKind() == JsonValueKind.Number ? (int)a.AsDouble() : 0))
            {
                return Plain(404, "module not connected");
            }

            return Json(Modules(dmc)[serial]?.DeepClone() ?? new JsonObject());
        }));
        app.MapDelete("/modules/{serial}", (string serial) =>
            !SerialPattern().IsMatch(serial.ToLowerInvariant()) ? Plain(400, "a DU serial is 8 to 64 hexadecimal characters")
            : dmc.Dus.Forget(serial.ToLowerInvariant()) ? Json(new JsonObject { ["forgotten"] = true }) : Plain(409, "module is connected; unplug it first"));

        // -- displays (editor), pop-outs, learning ------------------------------------------------------------
        app.MapGet("/displays", () =>
        {
            var config = dmc.Config.Snapshot();
            var profile = Profiles.Select(config, dmc.Camera.Title) ?? Profiles.Select(config, Str((config["popout"] as JsonObject)?["aircraft"]));
            return Json(new JsonObject { ["profile"] = profile?.Key, ["displays"] = dmc.Displays.Describe(profile) });
        });
        app.MapPost("/displays", async (HttpRequest request) => await Guarded(async () =>
        {
            var body = await Body(request);
            return Json(dmc.Displays.Add(Str(body["name"]), body));
        }));
        app.MapPost("/displays/{name}", async (string name, HttpRequest request) => await Guarded(async () => Json(dmc.Displays.Update(name, await Body(request)))));
        app.MapDelete("/displays/{name}", (string name) => GuardedSync(() =>
        {
            dmc.Displays.Remove(name);
            return Json(new JsonObject { ["removed"] = name });
        }));
        app.MapPost("/displays/{name}/learn", async (string name, HttpRequest request) => await Guarded(async () =>
        {
            try
            {
                var view = Str((await Body(request))["view"]) ?? "standard";
                dmc.Learner.Start(name, view == "mine" ? "copilot" : view);
                return Json(Learn(dmc));
            }
            catch (InvalidOperationException ex)
            {
                return Plain(409, ex.Message);
            }
        }));
        app.MapPost("/learn/cancel", () =>
        {
            dmc.Learner.Cancel();
            return Json(Learn(dmc));
        });
        app.MapPost("/displays/{name}/close", (string name) =>
        {
            if (dmc.Displays.Get(name) is not { } entry)
            {
                return Plain(404, $"unknown display '{name}'");
            }

            if (dmc.Learner.State.Busy)
            {
                return Plain(409, "busy learning a display");
            }

            var window = entry.Capture.Window;
            var closed = window is not null && entry.Capture.HasWindow && dmc.ClosePopout(name, window);
            return Json(new JsonObject { ["closed"] = closed });
        });
        app.MapPost("/popouts/close-strays", () =>
        {
            var strays = PopoutProcedure.StrayPopouts();
            strays.ForEach(w => WindowFinder.Close(w.Handle));
            return Json(new JsonObject { ["closed"] = strays.Count });
        });
        // Updates of the DMC from GitHub Releases (#76): check now, install (the user's click), switch the check on or off.
        app.MapPost("/update/check", async () =>
        {
            await dmc.Updater.CheckAsync();
            return Json(dmc.Updater.ToJson());
        });
        app.MapPost("/update/install", () => dmc.Boards.Installing ? Plain(409, BoardBusy)
            : dmc.Updater.BeginInstall() ? Results.Json(dmc.Updater.ToJson(), statusCode: 202)
            : Plain(409, dmc.Updater.Error));
        app.MapPost("/update/settings", async (HttpRequest request) => await Guarded(async () =>
        {
            var body = await Body(request);
            if (body["check"] is not { } check || check.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
            {
                return Plain(400, "check must be true or false");
            }

            dmc.Updater.SetEnabled(check.GetValue<bool>());
            dmc.Log($"update check {(check.GetValue<bool>() ? "on" : "off")}");
            return Json(dmc.Updater.ToJson());
        }));
        JsonObject PopoutJson()
        {
            var s = PopoutSettings.From(dmc.Config.Snapshot());
            return new JsonObject { ["camera_restore_key"] = s.RestoreKey, ["auto"] = s.Auto, ["warn_s"] = s.WarnSeconds };
        }

        app.MapGet("/popout/settings", () => Json(PopoutJson()));
        app.MapPost("/popout/settings", async (HttpRequest request) => await Guarded(async () =>
        {
            var body = await Body(request);
            if (body["auto"] is { } auto)                   // the switch on the Setup tab: only what is sent changes
            {
                if (auto.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                {
                    return Plain(400, "auto must be true or false");
                }

                dmc.SetAutoPopout(auto.GetValue<bool>());
            }

            if (!body.ContainsKey("camera_restore_key"))
            {
                return Json(PopoutJson());
            }

            var key = (Str(body["camera_restore_key"]) ?? "").Trim().ToLowerInvariant();
            try
            {
                if (key.Length > 0)
                {
                    Input.ParseCombo(key);
                    var parts = key.Split('+', StringSplitOptions.TrimEntries);
                    if (parts.Contains("alt") && parts.Contains("f4"))
                    {
                        return Plain(400, "alt+f4 would close the simulator");        // pressed into the sim after every pop-out (#4)
                    }
                }
            }
            catch (FormatException ex)
            {
                return Plain(400, ex.Message);
            }

            dmc.Config.Update(root => ConfigFile.Section(root, "popout")["camera_restore_key"] = key.Length > 0 ? key : null);
            return Json(PopoutJson());
        }));

        // -- stopping: only from this PC ------------------------------------------------------------------------
        app.MapPost("/shutdown", (HttpContext http) =>
        {
            if (!RequestGuard.FromThisPc(http.Connection.RemoteIpAddress))      // also by its own address, if "server.host" names one
            {
                return Results.StatusCode(403);
            }

            if (dmc.Boards.Installing)
            {
                return Plain(409, BoardBusy);                // --quit and the setup program say so instead of cutting it off
            }

            shutdown();
            return Json(new JsonObject { ["stopping"] = true });
        });
    }

    // -- /status ---------------------------------------------------------------------------------------------
    public static JsonObject Status(DmcRuntime dmc)
    {
        var popout = dmc.PopoutState ?? new AutoPopoutState("off", "auto pop-out disabled", [], null);
        var sim = dmc.ActiveSim;
        var brightness = sim.BrightnessStatus();
        var strays = PopoutProcedure.SimMainWindow() is null ? [] : PopoutProcedure.StrayPopouts();
        var dus = dmc.Dus.Status();
        var advice = dmc.Advisor.Advise(new AdvisorInput(
            dmc.Displays.All.Select(e => (e.Name, e.Capture.Counters.Received, InUse(dmc, e), e.Capture.HasWindow, e.Capture.CurrentFps, dmc.Displays.IsSimDisplay(e.Name))).ToList(),
            dus.Select(d => (d.Serial, d.Label, d.Alive, string.Join("+", Shows(d)), Firmware.IsOutdated(d.Info?.Firmware, dmc.FirmwareVersion), d.Health)).ToList(),      // tiles count as showing something
            strays.Count, popout.Status, popout.Detail, popout.Missing, brightness.Running, brightness.Map.Count == 0, brightness.Standdown, brightness.Aircraft));

        return new JsonObject
        {
            ["version"] = dmc.Version,
            ["build"] = dmc.Build,
            ["engine"] = ".NET",
            ["firmware_version"] = dmc.FirmwareVersion,
            ["update"] = dmc.Updater.ToJson(),
            ["firmware_image"] = FirmwareSummary(dmc),
            ["firmware_image_p4v3"] = FirmwareSummary(dmc, v3: true),
            ["process"] = new JsonObject { ["priority"] = dmc.Process.Priority, ["affinity"] = new JsonArray([.. dmc.Process.Affinity.Select(c => (JsonNode)c)]), ["affinity_why"] = dmc.Process.Why },
            ["displays"] = Displays(dmc),
            ["modules"] = Modules(dmc),
            ["brightness"] = new JsonObject
            {
                ["enabled"] = dmc.BrightnessEnabled, ["source"] = sim.Id == "xplane" ? "x-plane" : "simconnect", ["running"] = brightness.Running, ["aircraft"] = brightness.Aircraft,
                ["standdown"] = brightness.Standdown, ["error"] = brightness.Running ? "" : "sim not running",
                ["map"] = new JsonObject(brightness.Map.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
            },
            ["sim"] = new JsonObject
            {
                ["name"] = sim.Name, ["connected"] = sim.Connected, ["fps"] = sim.Fps is { } f ? Math.Round(f, 1) : null, ["aircraft"] = sim.Aircraft,
                ["in_cockpit"] = sim.InCockpit, ["profile"] = sim.ProfileKey,
            },
            ["learn"] = Learn(dmc),
            ["strays"] = new JsonArray([.. strays.Select(w => (JsonNode)new JsonObject
            {
                ["hwnd"] = w.Handle, ["title"] = w.Title, ["size"] = new JsonArray(w.Client.Width, w.Client.Height), ["position"] = new JsonArray(w.Window.Left, w.Window.Top),
            })]),
            ["popout"] = new JsonObject
            {
                ["status"] = popout.Status, ["detail"] = popout.Detail, ["missing"] = new JsonArray([.. popout.Missing.Select(n => (JsonNode)n)]),
                ["last_attempt"] = popout.LastAttempt?.ToString("HH:mm:ss"), ["auto"] = dmc.AutoPopoutOn,
            },
            ["advice"] = new JsonArray([.. advice.Concat(UpdateAdvice(dmc)).Select(a => (JsonNode)new JsonObject
            {
                ["id"] = a.Id, ["level"] = a.Level, ["tab"] = a.Tab, ["title"] = a.Title, ["detail"] = a.Detail, ["steps"] = new JsonArray([.. a.Steps.Select(s => (JsonNode)s)]),
            })]),
            ["source_fps"] = new JsonObject(dmc.Advisor.RatesNow().Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)Math.Round(kv.Value, 1)))),
        };
    }

    /// <summary>The displays a DU shows: its tiles in tile mode, else its one display.</summary>
    private static IEnumerable<string> Shows(DuStatus d) =>
        d.Tiles.Count > 0 ? (d.Alive ? d.Layout.Select(l => l.Display) : d.Tiles.Select(t => t.Display))     // a tile left out is not shown
        : d.Display.Length > 0 ? [d.Display] : [];

    private static bool InUse(DmcRuntime dmc, DisplayEntry e) => dmc.Dus.IsShown(e.Name) || e.Slot.Clients > 0;

    private static JsonObject Displays(DmcRuntime dmc)
    {
        var result = new JsonObject();
        var dus = dmc.Dus.Status();                          // once, not once per display: it takes the DUs' lock
        foreach (var e in dmc.Displays.All)
        {
            var c = e.Capture.Counters;
            var window = e.Capture.HasWindow ? e.Capture.Window : null;
            result[e.Name] = new JsonObject
            {
                ["seq"] = e.Slot.Latest?.Seq ?? 0,
                ["size"] = new JsonArray(e.Slot.Width, e.Slot.Height),
                ["fps"] = e.Slot.Fps(),
                ["last_frame_age_s"] = e.Slot.LastPublished is { } at ? Math.Round((DateTime.UtcNow - at).TotalSeconds, 2) : null,
                ["jpeg_bytes"] = c.JpegBytes,
                ["backend"] = "wgc",
                ["error"] = window is null ? e.Capture.Error : "",
                ["clients"] = e.Slot.Clients,
                ["viewers"] = new JsonArray([.. e.Slot.Viewers.Select(v => (JsonNode)v)]),
                ["du_assigned"] = dus.Count(d => d.Alive && Shows(d).Contains(e.Name)),
                ["client_size"] = dmc.Dus.DisplaySize(e.Name) is { } cs ? new JsonArray(cs.Width, cs.Height) : new JsonArray(768, 768),
                ["capture_fps"] = e.Capture.CurrentFps,
                ["in_use"] = InUse(dmc, e),
                ["encode_ms"] = Math.Round(c.EncodeMs, 2),
                ["counters"] = new JsonObject { ["received"] = c.Received, ["throttled"] = c.Skipped, ["unchanged"] = c.Unchanged, ["published"] = c.Published },
                ["window"] = new JsonObject { ["hwnd"] = window is null ? null : $"0x{window.Handle:x}", ["title"] = window?.Title },
            };
        }

        return result;
    }

    /// <summary>Whether the page lists a DU: connected, or set up (a display, tiles or a label), so a missing one shows
    /// as missing and can be forgotten. A DU with only tiles was left out (review T3).</summary>
    public static bool Listed(DuStatus d) => d.Alive || d.HasScreen || d.Label.Length > 0;

    private static JsonObject Modules(DmcRuntime dmc)
    {
        var result = new JsonObject();
        foreach (var d in dmc.Dus.Status())
        {
            var conn = dmc.Dus.Connection(d.Serial);
            if (!Listed(d))
            {
                continue;                                    // an unconfigured DU simply disappears when unplugged: no ghosts
            }

            result[d.Serial] = new JsonObject
            {
                ["serial"] = d.Serial,
                ["description"] = conn?.Description ?? "",
                ["display"] = d.Display.Length > 0 ? d.Display : null,
                ["shows"] = new JsonArray([.. Shows(d).Select(n => (JsonNode)n)]),
                ["label"] = d.Label,
                ["alive"] = d.Alive,
                ["error"] = d.Alive ? "" : d.Error.Length > 0 ? d.Error : "not connected",
                ["info"] = conn?.InfoJson is { } info ? JsonNode.Parse(info.GetRawText()) : null,
                ["stats"] = conn?.StatsJson is { } stats ? JsonNode.Parse(stats.GetRawText()) : null,
                ["frames_sent"] = d.FramesSent,
                ["ident_active"] = d.Stats?.Ident ?? false,
                ["ping_ms"] = d.PingMs is { } ping ? Math.Round(ping, 1) : null,
                ["ota"] = new JsonObject { ["state"] = d.Ota.State.ToString().ToLowerInvariant(), ["progress"] = Math.Round(d.Ota.Progress, 3), ["message"] = d.Ota.Message },
                ["fw_outdated"] = Firmware.IsOutdated(d.Info?.Firmware, dmc.FirmwareVersion),
                // an integrated DU's panel power (usb-protocol.md 6a): what the DMC asks for, and whether the DU has the switch
                ["panel"] = conn is null ? null : new JsonObject { ["switch"] = conn.SupportsPanelPower, ["on"] = conn.PanelOn },
                ["brightness"] = new JsonObject { ["sent"] = d.BrightnessSent, ["sim"] = d.BrightnessSim is { } s ? Math.Round(s, 3) : null, ["source"] = d.BrightnessSim is null ? "manual" : "sim" },
                ["connected_s"] = conn is null ? null : Math.Round((DateTime.UtcNow - conn.ConnectedAt).TotalSeconds, 1),
                ["last_msg_age_s"] = conn is null ? null : Math.Round((DateTime.UtcNow - conn.LastMessageAt).TotalSeconds, 1),
                ["health"] = new JsonObject { ["bad"] = d.Health.Count > 0, ["reasons"] = new JsonArray([.. d.Health.Select(h => (JsonNode)h)]) },
                ["settings"] = new JsonObject
                {
                    ["display"] = d.Display, ["label"] = d.Label, ["brightness"] = d.Trim, ["screen"] = d.Screen,
                    ["tiles"] = d.Tiles.Count > 0 ? new JsonObject(d.Tiles.Select(t => KeyValuePair.Create(t.Display, (JsonNode?)new JsonObject { ["x"] = t.X, ["y"] = t.Y }))) : null,
                },
                ["layout"] = new JsonArray([.. d.Layout.Select(l => (JsonNode)new JsonObject { ["display"] = l.Display, ["x"] = l.Tile.X, ["y"] = l.Tile.Y, ["w"] = l.Tile.Width, ["h"] = l.Tile.Height })]),
                ["cards"] = d.Cards,
                ["layout_problem"] = d.LayoutProblem.Length > 0 ? d.LayoutProblem : null,
            };
        }

        return result;
    }

    private static JsonObject Learn(DmcRuntime dmc)
    {
        var s = dmc.Learner.State;
        return new JsonObject { ["status"] = s.Status, ["display"] = s.Display, ["detail"] = s.Detail, ["point"] = s.Point is { } p ? new JsonArray(p[0], p[1]) : null };
    }

    private static (JsonObject Value, long At) _firmware = (new JsonObject(), long.MinValue / 2), _firmwareP4v3 = (new JsonObject(), long.MinValue / 2);

    /// <summary>A newer GlassLink on GitHub, announced where the other advice is (#76).</summary>
    private static IEnumerable<Advice> UpdateAdvice(DmcRuntime dmc)
    {
        var u = dmc.Updater;
        if (u.Available && u.Latest is { } r)
        {
            yield return new Advice("update", "info", "system", $"GlassLink {r.Version} is available", $"This is {dmc.Version}.",
                u.Installed ? ["System tab: read what is new, then Install update. The installer asks Windows for permission, stops GlassLink, updates it and starts it again; afterwards the DUs are offered their new firmware."]
                            : ["This copy runs from a source checkout: update it with git pull and build it again."]);
        }
    }

    /// <summary>The image offered to the DUs with a v1.x chip (<paramref name="v3"/> false) or a v3.x one, read at most every
    /// 5 s. No path: the status page is open to the LAN, and a path names the user (review WEB).</summary>
    private static JsonObject FirmwareSummary(DmcRuntime dmc, bool v3 = false)
    {
        lock (typeof(Api))
        {
            var cached = v3 ? _firmwareP4v3 : _firmware;
            if (Environment.TickCount64 - cached.At > 5000)
            {
                JsonObject summary;
                try
                {
                    var image = Firmware.Load(dmc.FirmwareImagePathFor(v3 ? 300 : null));
                    summary = new JsonObject { ["available"] = true, ["version"] = image.Version, ["size"] = image.Size, ["modified"] = image.Modified.ToString("yyyy-MM-dd HH:mm") };
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    summary = new JsonObject { ["available"] = false, ["error"] = ex.Message };
                }

                cached = (summary, Environment.TickCount64);
                (_firmware, _firmwareP4v3) = v3 ? (_firmware, cached) : (cached, _firmwareP4v3);
            }

            return (JsonObject)cached.Value.DeepClone();
        }
    }

    // -- viewers ---------------------------------------------------------------------------------------------
    /// <summary>The viewer protocol: the client asks for the next frame with "n" and gets the newest one as soon as it
    /// is newer than what it has (8 bytes: sequence number and server milliseconds, then the JPEG). A lighter client
    /// (a phone on Wi-Fi) asks for a smaller picture with ?max=384 (longer side in pixels) and/or ?quality=70.</summary>
    private static async Task Viewer(DmcRuntime dmc, string name, HttpContext http)
    {
        if (dmc.Displays.Slot(name) is not { } slot || !http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = dmc.Displays.Slot(name) is null ? 404 : 400;
            return;
        }

        var max = int.TryParse(http.Request.Query["max"], out var m) ? Math.Clamp(m, 64, 4096) : 0;
        var quality = int.TryParse(http.Request.Query["quality"], out var q) ? Math.Clamp(q, 20, 100) : 0;
        using var lighter = Transcoder.Wanted(max, quality) ? new Transcoder(max, quality) : null;
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        using var ends = Ends(http);
        // a display that is removed (and perhaps added again) has another slot: this one never gets a picture any more
        bool StillThere() => ReferenceEquals(dmc.Displays.Slot(name), slot);
        var viewer = slot.AddViewer(ViewerOf(http));
        try
        {
            var hello = new JsonObject { ["type"] = "hello", ["name"] = name, ["size"] = new JsonArray(slot.Width, slot.Height), ["version"] = dmc.Version };
            await socket.SendAsync(Encoding.UTF8.GetBytes(hello.ToJsonString()), WebSocketMessageType.Text, true, ends.Token);
            var buffer = new byte[64];
            uint last = 0;
            while (socket.State == WebSocketState.Open)
            {
                var received = await socket.ReceiveAsync(buffer, ends.Token);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (received.MessageType != WebSocketMessageType.Text || received.Count != 1 || buffer[0] != (byte)'n')
                {
                    continue;
                }

                Frame? frame = null;
                while (frame is null && socket.State == WebSocketState.Open && StillThere())
                {
                    frame = await slot.WaitNewerAsync(last, 1000, ends.Token);
                    if (frame is { Jpeg.IsEmpty: true })
                    {
                        (last, frame) = (frame.Seq, null);   // its JPEG could not be made: the next one
                    }
                }

                if (frame is null)
                {
                    break;                                   // closed, or the display was removed: the page asks again and is told
                }

                var jpeg = lighter is null ? frame.Jpeg : await Task.Run(() => lighter.Convert(frame.Jpeg, frame.Seq, slot.Width, slot.Height));
                var message = new byte[8 + jpeg.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(message, frame.Seq);
                BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), (uint)(Environment.TickCount64 & 0xFFFFFFFF));
                jpeg.CopyTo(message.AsMemory(8));
                await socket.SendAsync(message, WebSocketMessageType.Binary, true, ends.Token);
                last = frame.Seq;
            }

            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ends.Token);     // said goodbye, not cut off
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
        }
        finally
        {
            viewer.Dispose();
        }
    }

    /// <summary>A viewer stream ends when its client goes or the DMC stops: a stop does not wait for open viewers (review DMC-10).</summary>
    private static CancellationTokenSource Ends(HttpContext http) => CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted,
        http.RequestServices.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None);

    private static string ViewerOf(HttpContext http) =>
        ViewerNames.Describe(http.Request.Headers.UserAgent.ToString(), http.Connection.RemoteIpAddress is { } ip && System.Net.IPAddress.IsLoopback(ip));

    private static async Task Mjpeg(DmcRuntime dmc, string name, HttpContext http)
    {
        if (dmc.Displays.Slot(name) is not { } slot)
        {
            http.Response.StatusCode = 404;
            return;
        }

        const string boundary = "glasslinkframe";
        http.Response.ContentType = $"multipart/x-mixed-replace; boundary={boundary}";
        http.Response.Headers.CacheControl = "no-cache, no-store";
        using var ends = Ends(http);
        var viewer = slot.AddViewer(ViewerOf(http));
        try
        {
            uint last = 0;
            while (!ends.IsCancellationRequested && ReferenceEquals(dmc.Displays.Slot(name), slot))      // until the display is removed
            {
                if (await slot.WaitNewerAsync(last, 1000, ends.Token) is not { } frame)
                {
                    continue;
                }

                if (frame.Jpeg.IsEmpty)
                {
                    last = frame.Seq;                        // its JPEG could not be made: the next one
                    continue;
                }

                await http.Response.Body.WriteAsync(Encoding.ASCII.GetBytes($"--{boundary}\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Jpeg.Length}\r\n\r\n"), ends.Token);
                await http.Response.Body.WriteAsync(frame.Jpeg, ends.Token);
                await http.Response.Body.WriteAsync("\r\n"u8.ToArray(), ends.Token);
                await http.Response.Body.FlushAsync(ends.Token);
                last = frame.Seq;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
        }
        finally
        {
            viewer.Dispose();
        }
    }

    // -- helpers ---------------------------------------------------------------------------------------------
    private const string BoardBusy = "a board is being set up: wait until it is written (a half-written board does not start)";

    /// <summary>Errors are plain text: the status page shows them to the user as they are.</summary>
    private static IResult Plain(int status, string message) => Results.Text(message, "text/plain; charset=utf-8", Encoding.UTF8, status);

    private static IResult Json(JsonNode node) => Results.Text(node.ToJsonString(), "application/json");

    private static string? Str(JsonNode? node) => node is not null && node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    /// <summary>The JSON object a POST sent; empty when there is none. A body sent in chunks has no Content-Length and is
    /// read all the same (review DMC-13).</summary>
    public static async Task<JsonObject> Body(HttpRequest request)
    {
        if (request.ContentLength is 0)
        {
            return [];
        }

        try
        {
            return await JsonNode.ParseAsync(request.Body, documentOptions: ConfigFile.ReadOptions) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>A change that fails says why in words: a wrong value (400) or a configuration that could not be saved (500,
    /// e.g. config.json open in an editor that locks it), never an empty 500 (review DMC-8).</summary>
    public static async Task<IResult> Guarded(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is DisplayException or IOException or UnauthorizedAccessException)
        {
            return Failed(ex);
        }
    }

    private static IResult GuardedSync(Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is DisplayException or IOException or UnauthorizedAccessException)
        {
            return Failed(ex);
        }
    }

    private static IResult Failed(Exception ex) =>
        ex is DisplayException ? Plain(400, ex.Message) : Plain(500, $"the change could not be saved: {ex.Message}");
}
