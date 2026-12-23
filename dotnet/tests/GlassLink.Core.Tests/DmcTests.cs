using System.Text.Json.Nodes;
using GlassLink.Core.Config;
using GlassLink.Core.Du;
using GlassLink.Dmc;

namespace GlassLink.Core.Tests;

public class AdvisorTests
{
    private long _now = 1_000_000;

    private Advisor Make(GpuFacts? gpu = null, SimFacts? sim = null) =>
        new(() => gpu ?? new GpuFacts(false, false, false, false, false), () => sim ?? new SimFacts(null, null), () => _now);

    private static AdvisorInput Input(long received, bool inUse = true, bool hasWindow = true, double cap = 40, bool simDisplay = true) =>
        new([("pfd", received, inUse, hasWindow, cap, simDisplay)], [], 0, "idle", "", [], false, false, null, "");

    private IReadOnlyList<Advice> Run(Advisor advisor, double fps, int seconds, Func<long, AdvisorInput> input, ref long received)
    {
        IReadOnlyList<Advice> last = [];
        for (var i = 0; i < seconds / 2; i++)
        {
            _now += 2000;
            received += (long)(fps * 2);
            last = advisor.Advise(input(received));
        }

        return last;
    }

    [Fact]
    public void Set_up_a_board_finds_the_shipped_flash_set_in_an_installed_or_unpacked_copy_and_a_checkouts_own_build()
    {
        var root = Directory.CreateTempSubdirectory("glasslink-flashsets").FullName;
        try
        {
            var shipped = Path.Combine(root, "firmware", "flash", "v1");
            var built = Path.Combine(root, "firmware", "build");
            Directory.CreateDirectory(shipped);
            File.WriteAllText(Path.Combine(shipped, "flash_args"), "--flash_size keep");
            Assert.Equal(shipped, DmcRuntime.FlashSetFolder(installed: false, shipped, built));   // the release zip, unpacked: no build
            Directory.CreateDirectory(built);
            File.WriteAllText(Path.Combine(built, "flash_args"), "--flash_size 16MB");
            Assert.Equal(built, DmcRuntime.FlashSetFolder(installed: false, shipped, built));     // a checkout: its own build
            Assert.Equal(shipped, DmcRuntime.FlashSetFolder(installed: true, shipped, built));    // installed: only what came with it
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void A_throttled_display_in_use_is_reported_after_a_while_not_at_once()
    {
        var advisor = Make(new GpuFacts(true, false, true, false, false), new SimFacts(1, "FSRFG"));
        long received = 0;
        Assert.Empty(Run(advisor, 13, 6, r => Input(r), ref received));                       // too early
        var found = Run(advisor, 13, 10, r => Input(r), ref received);
        Assert.Equal(["slow_source"], found.Select(a => a.Id));
        Assert.StartsWith("AMD Fluid Motion Frames is switched ON", found[0].Steps[0]);        // the proven cause comes first
        Assert.Contains(found[0].Steps, s => s.Contains("Glass cockpit refresh rate is Medium."));
        Assert.DoesNotContain(found[0].Steps, s => s.Contains("NVIDIA"));
        Assert.NotEmpty(Run(advisor, 30, 4, r => Input(r), ref received));                     // back to 30: stays a little, no flicker
        Assert.Empty(Run(advisor, 30, 6, r => Input(r), ref received));                        // and goes away once it has stayed back 8 s
    }

    [Fact]
    public void Only_windows_of_the_sim_in_use_with_a_window_can_be_a_slow_source()
    {
        long a = 0, b = 0, c = 0, d = 0;
        Assert.Empty(Run(Make(), 1, 20, r => Input(r, simDisplay: false), ref a));             // a test pattern may be slow
        Assert.Empty(Run(Make(), 1, 20, r => Input(r, inUse: false, cap: 1), ref b));          // the preview rate of an unused display
        Assert.Empty(Run(Make(), 0, 20, r => Input(r, hasWindow: false), ref c));              // no window: another rule's business
        Assert.Empty(Run(Make(), 30, 20, r => Input(r), ref d));
    }

    [Fact]
    public void Steps_follow_the_graphics_card()
    {
        var nvidia = Advisor.SlowSourceSteps(new GpuFacts(false, true, false, false, false), new SimFacts(2, null));
        Assert.Contains(nvidia, s => s.Contains("Smooth Motion"));
        Assert.DoesNotContain(nvidia, s => s.Contains("Glass cockpit refresh rate is"));       // already High
        Assert.Contains("check that the preset is Default", Advisor.SlowSourceSteps(new GpuFacts(true, false, false, false, false), new SimFacts(null, null))[0]);
        Assert.Contains(Advisor.SlowSourceSteps(new GpuFacts(false, false, false, false, false), new SimFacts(null, null)), s => s.Contains("driver-level frame generation"));
        Assert.Contains(Advisor.SlowSourceSteps(new GpuFacts(true, false, false, true, false), new SimFacts(null, null)), s => s.Contains("frame rate limit is active"));
    }

    [Fact]
    public void Du_and_pop_out_rules()
    {
        var input = new AdvisorInput([],
        [
            ("aa11bb22cc", "DU1", true, "pfd", true, ["transfer 22 ms"]),
            ("dd44ee55ff", "", true, "", false, []),
            ("0011223344", "", false, "", true, []),
        ], 1, "gave_up", "", ["fo_nd"], false, false, null, "");
        var advice = Make().Advise(input);
        Assert.Equal(["du_behind:aa11bb22cc", "fw:aa11bb22cc", "unassigned:dd44ee55ff", "strays", "popout_gave_up"], advice.Select(a => a.Id));
        Assert.All(advice, a => Assert.True(a.Title.Length > 0 && a.Steps.Count > 0 && a.Level is "warn" or "info" && a.Tab.Length > 0));
    }

    [Fact]
    public void A_missing_simconnect_dll_is_said_in_words()
    {
        var input = new AdvisorInput([], [], 0, "waiting", GlassLink.Sim.SimConnectClient.LibraryMissing, [], false, false, null, "");
        var advice = Assert.Single(Make().Advise(input));
        Assert.Equal(("simconnect_missing", "system"), (advice.Id, advice.Tab));
        Assert.Contains(advice.Steps, s => s.Contains("SDK Installer"));
    }

    [Fact]
    public void A_du_that_cannot_keep_up_gets_its_own_advice_not_the_usb_steps()
    {
        var input = new AdvisorInput([],
        [
            ("aa11bb22cc", "MIP", true, "pfd, nd", false, ["shows 12 fps: its pictures come faster than it draws them"]),
            ("dd44ee55ff", "ECAM", true, "ecam_upper", false, ["shows 15 fps: its pictures come faster than it draws them", "transfer 22 ms"]),
        ], 0, "", "", [], false, false, null, "");
        var advice = Make().Advise(input);
        Assert.Equal(["du_slow:aa11bb22cc", "du_slow:dd44ee55ff", "du_behind:dd44ee55ff"], advice.Select(a => a.Id));
        Assert.Contains("fewer than 20", advice[0].Title);
        Assert.Equal("transfer 22 ms", advice[2].Detail);            // the USB advice keeps only what is about the link
    }

    [Fact]
    public void Sim_settings_are_read_from_usercfg()
    {
        var facts = Advisor.ParseSimFacts("{Graphics\n\tFrameGeneration FSRFG\n\t{GlassCockpitsRefreshRate\n\t\tQuality 1\n\t}\n}\n{GraphicsVR\n\t{GlassCockpitsRefreshRate\n\t\tQuality 2\n\t}\n}\n");
        Assert.Equal((1, "FSRFG"), (facts.GlassRefresh, facts.FrameGeneration));               // the desktop block, not VR
        Assert.Null(Advisor.ParseSimFacts("").GlassRefresh);
    }
}

public class RegistryAndFirmwareTests
{
    private static (DisplayRegistry Registry, ConfigFile Config, List<string> Removed) Make()
    {
        var config = new ConfigFile((JsonObject)JsonNode.Parse("""{"displays":{"pfd":{"match":{"title":"nothing matches this 7f3a"},"client_size":[768,768],"position":[2600,0]}}}""")!);
        var removed = new List<string>();
        var registry = new DisplayRegistry(config, _ => false, _ => { }) { Removed = removed.Add };
        return (registry, config, removed);
    }

    [Fact]
    public void Add_gets_a_title_a_size_and_a_free_parking_slot()
    {
        var (registry, _, _) = Make();
        using var r = registry;
        var added = registry.Add("  FO_PFD ", null);
        Assert.Equal("GlassLink:fo_pfd", added["match"]!["title_exact"]!.GetValue<string>());
        Assert.Equal("[3400,0]", added["position"]!.ToJsonString());                           // 2600,0 is taken by pfd
        Assert.Equal("[4200,0]", registry.Add("fo_nd", null)["position"]!.ToJsonString());
        // exact titles: the window of a display called "ecam_upper" is not also the window of one called "ecam"
        var ecam = GlassLink.Capture.Windows.WindowMatch.From(registry.Add("ecam", null)["match"] as JsonObject);
        Assert.False(ecam.Matches(new GlassLink.Capture.Windows.WindowInfo(1, "GlassLink:ecam_upper", "AceApp", "FlightSimulator2024.exe", false, default, default, default)));
        Assert.True(ecam.Matches(new GlassLink.Capture.Windows.WindowInfo(1, "GlassLink:ecam", "AceApp", "FlightSimulator2024.exe", false, default, default, default)));
        Assert.NotNull(registry.Slot("fo_pfd"));
        foreach (var bad in new[] { "", "1pfd", "FO PFD", "pfd!", new string('x', 30) })
        {
            Assert.Throws<DisplayException>(() => registry.Add(bad, null));
        }

        Assert.Throws<DisplayException>(() => registry.Add("pfd", null));
    }

    [Fact]
    public void Diagnostics_blank_out_who_and_where_the_user_is_but_keep_what_a_helper_needs()
    {
        var redact = Diagnostics.Redactor("Thomas", ["SIMPC", "simpc-with-a-long-name"], ["home.lan", "", "lan"]);
        var log = """
            14:52:53 GlassLink DMC 0.10.0 (2c5afa4), configuration C:\Users\Thomas\AppData\Local\GlassLink\config.json
            14:52:54 firmware at C:\Users\THOMAS~1\Downloads\glasslink_du.bin, status page http://localhost:8765/
            refused GET / from 192.168.1.20: this DMC answers only to its own names and addresses, not 'simpc.home.lan'
            listening on 127.0.0.1 and 0.0.0.0, link-local fe80::1234:5678%12 and ::1
            22:12:21 DU 1501f789b4fad0865624c341 fw 0.10.0 on SIMPC
            refused GET / from 2a02:1234:5678::42 and [fe80::99%7]:51000, host simpc-with-a-long-name.lan
            profile "C:\Users\Jane Doe\AppData\Local\GlassLink", mail someone@example.com
            flight plan loaded, the lan cable, home screen, adapter a1:b2:c3:d4:e5:f6
            """;
        var r = redact(log);
        foreach (var gone in new[] { "Thomas", "Jane", "Doe", "THOMAS~1", "192.168.1.20", "simpc", "home.lan", "fe80::1234:5678", "2a02", "fe80::99", "someone", "example.com" })
        {
            Assert.DoesNotContain(gone, r, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var kept in new[] { @"C:\Users\<user>\AppData", "127.0.0.1", "0.0.0.0", "::1", "14:52:53", "22:12:21", "1501f789b4fad0865624c341", "0.10.0",
                     "<pc>.<domain>", "flight plan", "the lan cable", "home screen", "a1:b2:c3:d4:e5:f6", "<email>" })
        {
            Assert.Contains(kept, r);                                // times, versions and DU serials are what a helper reads
        }

        // a short user name would mangle the log as a word: it is blanked in paths only (review DMC-3)
        var shortName = Diagnostics.Redactor("dev", ["SIMPC"], [])(@"a dev build at C:\Users\dev\GlassLink");
        Assert.Equal(@"a dev build at C:\Users\<user>\GlassLink", shortName);

        var zip = Diagnostics.Zip([("logs/dmc.log", log)], redact);
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip));
        using var reader = new StreamReader(archive.GetEntry("logs/dmc.log")!.Open());
        Assert.Equal(r, reader.ReadToEnd());
    }

    [Fact]
    public void A_priority_or_cpus_windows_refuses_are_said_and_do_not_stop_the_dmc_from_starting()
    {
        using var none = new System.Diagnostics.Process();                 // stands for a process a job object keeps from choosing
        Assert.NotNull(DmcRuntime.Apply(none, "below_normal", [0]));      // the reason, not an exception at start (review DMC-12)
    }

    [Fact]
    public void A_stop_waits_for_a_board_being_written_and_a_second_job_is_refused_meanwhile()
    {
        using var written = new ManualResetEventSlim();
        var boards = new BoardSetup(null!) { Work = (_, _) => written.Wait() };
        Assert.True(boards.WaitIdle(TimeSpan.Zero));                  // nothing to wait for
        Assert.True(boards.Start("COM5", install: true));
        Assert.True(boards.Installing);                               // /shutdown and /update/install refuse now (review DMC-7)
        Assert.False(boards.Start("COM6", install: false));
        Assert.False(boards.WaitIdle(TimeSpan.FromMilliseconds(50)));
        written.Set();
        Assert.True(boards.WaitIdle(TimeSpan.FromSeconds(5)));        // a stop goes on once the board is complete
    }

    [Fact]
    public void After_a_fatal_error_the_captures_are_closed_but_never_waited_for_longer_than_the_limit()
    {
        Assert.True(DmcRuntime.Within(() => { }, TimeSpan.FromSeconds(2)));
        Assert.False(DmcRuntime.Within(() => throw new InvalidOperationException("broken"), TimeSpan.FromSeconds(2)));
        var started = Environment.TickCount64;
        using var never = new ManualResetEventSlim();
        Assert.False(DmcRuntime.Within(() => never.Wait(), TimeSpan.FromMilliseconds(200)));       // a lock the crashed thread holds
        Assert.InRange(Environment.TickCount64 - started, 150, 2000);
        never.Set();
    }

    [Fact]
    public void The_example_configuration_a_new_install_starts_from_finds_each_display_by_its_exact_title()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "config.example.json")))
        {
            folder = folder.Parent;
        }

        Assert.NotNull(folder);
        var example = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(folder.FullName, "config.example.json")))!;
        var displays = (JsonObject)example["displays"]!;
        Assert.Equal(6, displays.Count);
        foreach (var (name, node) in displays)
        {
            var match = GlassLink.Capture.Windows.WindowMatch.From(node!["match"] as JsonObject);
            Assert.Equal("GlassLink:" + name, match.TitleExact);
            Assert.Null(match.Title);                                                                // "GlassLink:pfd" is part of "GlassLink:pfd2"
            Assert.True(match.Matches(new GlassLink.Capture.Windows.WindowInfo(1, "GlassLink:" + name, "AceApp", "FlightSimulator2024.exe", false, default, default, default)));
        }

        Assert.Equal(8765, DmcRuntime.PortFrom(example["server"]));
    }

    [Fact]
    public void Update_validates_keeps_the_frame_slot_and_remove_tells_the_du_manager()
    {
        var (registry, config, removed) = Make();
        using var r = registry;
        registry.StartAll();
        var slot = registry.Slot("pfd");
        var updated = registry.Update("pfd", (JsonObject)JsonNode.Parse("""{"client_size":[800,800],"fps":"12","quality":null,"bogus":1}""")!);
        Assert.Equal(("[800,800]", 12.0), (updated["client_size"]!.ToJsonString(), updated["fps"]!.GetValue<double>()));
        var full = registry.Update("pfd", (JsonObject)JsonNode.Parse("""{"client_size":[1920,1080]}""")!);
        Assert.Equal("[1920,1072]", full["client_size"]!.ToJsonString());      // down to whole blocks: 1088 would not fit a 1080p DU (#62)
        Assert.False(updated.ContainsKey("bogus"));
        Assert.Same(slot, registry.Slot("pfd"));                                               // a DU showing it sees the frame numbers continue
        foreach (var bad in new[] { """{"fps":500}""", """{"client_size":[1,2]}""", """{"client_size":"wide"}""", """{"quality":5}""" })
        {
            Assert.Throws<DisplayException>(() => registry.Update("pfd", (JsonObject)JsonNode.Parse(bad)!));
        }

        registry.Remove("pfd");
        Assert.Equal(["pfd"], removed);
        Assert.Null(registry.Slot("pfd"));
        Assert.False(((JsonObject)config.Root["displays"]!).ContainsKey("pfd"));
        Assert.Throws<DisplayException>(() => registry.Remove("pfd"));
    }

    [Fact]
    public void Max_size_shrinks_a_picture_by_area_averaging_to_whole_16_pixel_blocks()
    {
        const int w = 64, h = 32;
        var pixels = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                pixels[(y * w + x) * 4] = (byte)(x < 32 ? 0 : 200);      // blue: left half 0, right half 200
                pixels[(y * w + x) * 4 + 3] = 255;
            }
        }

        var downscale = new GlassLink.Capture.Downscale();
        Assert.Null(downscale.Fit(pixels, w, h, w * 4, 64));       // fits already
        Assert.Equal((48, 16), downscale.Fit(pixels, w, h, w * 4, 56) is { } f ? (f.Width, f.Height) : default);   // never past max_size (#62)
        var (small, sw, sh) = downscale.Fit(pixels, w, h, w * 4, 32)!.Value;
        Assert.Equal((32, 16), (sw, sh));
        Assert.Equal(0, small[0]);                                        // left
        Assert.Equal(200, small[31 * 4]);                                 // right
        Assert.Equal(255, small[3]);                                      // alpha kept
        var (_, ow, oh) = downscale.Fit(pixels, w, h, w * 4, 40)!.Value;
        Assert.Equal((0, 0), (ow % 16, oh % 16));                         // the DU's decoder works in 16 x 16 blocks
    }

    [Theory]
    [InlineData(200, 120, 128, 0)]
    [InlineData(208, 208, 96, 24)]           // rows further apart than they are long, as a decoder may give them
    [InlineData(97, 333, 160, 4)]
    public void A_shrunk_picture_is_the_average_of_the_area_each_pixel_covers(int w, int h, int max, int padding)
    {
        var stride = w * 4 + padding;
        var pixels = new byte[stride * h];
        new Random(5).NextBytes(pixels);
        var downscale = new GlassLink.Capture.Downscale();
        downscale.Fit(new byte[64 * 64 * 4], 64, 64, 256, 32);             // another size before: nothing of it stays
        for (var again = 0; again < 2; again++)
        {
            var (small, sw, sh) = downscale.Fit(pixels, w, h, stride, max)!.Value;
            var (rx, ry) = (w / (double)sw, h / (double)sh);
            for (var i = 0; i < sw * sh * 4; i += 37)                         // each colour of pixels all over the picture
            {
                var (x, y, c) = (i / 4 % sw, i / 4 / sw, i % 4);
                double sum = 0;
                for (var sy = (int)(y * ry); sy < Math.Min(h, Math.Ceiling((y + 1) * ry)); sy++)
                {
                    for (var sx = (int)(x * rx); sx < Math.Min(w, Math.Ceiling((x + 1) * rx)); sx++)
                    {
                        sum += pixels[sy * stride + sx * 4 + c] * (Math.Min((x + 1) * rx, sx + 1) - Math.Max(x * rx, sx)) * (Math.Min((y + 1) * ry, sy + 1) - Math.Max(y * ry, sy));
                    }
                }

                Assert.InRange(small[i], sum / rx / ry - 0.51, sum / rx / ry + 0.51);
            }
        }
    }

    [Fact]
    public void A_removed_display_added_again_has_another_slot_and_odd_sizes_are_refused_in_words()
    {
        var (registry, _, _) = Make();
        using var r = registry;
        registry.StartAll();
        var before = registry.Slot("pfd");
        registry.Remove("pfd");
        registry.Add("pfd", null);
        Assert.NotSame(before, registry.Slot("pfd"));                      // what an open viewer's stream looks at to end
        foreach (var bad in new[] { """{"client_size":[null,768]}""", """{"position":[0,null]}""", """{"client_size":[{},[]]}""" })
        {
            Assert.Throws<DisplayException>(() => registry.Update("pfd", (JsonObject)JsonNode.Parse(bad)!));
        }
    }

    [Fact]
    public void A_board_job_that_fails_in_an_unexpected_way_ends_as_failed_and_not_the_dmc()
    {
        var said = new List<string>();
        var boards = new BoardSetup(null!) { Work = (_, _) => throw new ArgumentOutOfRangeException("progress"), Log = said.Add };
        Assert.True(boards.Start("COM5", install: true));
        Assert.True(boards.WaitIdle(TimeSpan.FromSeconds(5)));
        Assert.False(boards.Installing);
        Assert.False(boards.Job!.Ok);
        Assert.Contains("ArgumentOutOfRangeException", Assert.Single(said));
        Assert.True(boards.Start("COM5", install: true));                  // and it can be tried again
        Assert.True(boards.WaitIdle(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("0.0.0.0", "http://*:8765", "http://localhost:8765/", true)]
    [InlineData("127.0.0.1", "http://127.0.0.1:8765", "http://localhost:8765/", true)]
    [InlineData("192.168.1.20", "http://192.168.1.20:8765", "http://192.168.1.20:8765/", true)]
    [InlineData("fd00::20", "http://[fd00::20]:8765", "http://[fd00::20]:8765/", true)]
    [InlineData("simpc", "http://simpc:8765", "http://localhost:8765/", false)]
    public void The_status_page_is_opened_where_the_dmc_listens(string host, string listens, string opened, bool understood)
    {
        Assert.Equal((listens, opened, understood), (Listen.Url(host, 8765), Listen.LocalUrl(host, 8765), Listen.Understood(host)));
    }

    [Fact]
    public void A_port_the_dmc_cannot_have_is_explained_and_one_shared_with_another_program_is_noticed()
    {
        string Said(Exception ex) => Listen.Problem(ex, "192.168.1.20", 55900);
        Assert.Contains("reserved", Said(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AccessDenied)));
        Assert.Contains("not an address of this PC", Said(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AddressNotAvailable)));
        Assert.Contains("1 to 65535", Said(new ArgumentOutOfRangeException("port")));
        Assert.Contains("another program", Said(new IOException("address already in use.")));

        var any = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 8765);
        var wsl = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 8765);
        Assert.Null(Listen.HeldByAnother(8765, [any, new(System.Net.IPAddress.Loopback, 80)]));
        Assert.Equal(wsl, Listen.HeldByAnother(8765, [any, wsl]));          // 127.0.0.1:8765 is then that program's page, not ours
    }

    [Fact]
    public void The_sim_launch_entry_is_added_and_removed_without_touching_the_others()
    {
        var file = Path.Combine(Path.GetTempPath(), $"glasslink-exe-{Guid.NewGuid():N}.xml");
        File.WriteAllText(file, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<SimBase.Document Type=\"Launch\" version=\"1,0\">\n  <Descr>Launch</Descr>\n  <Launch.Addon>\n    <Name>FSUIPC7</Name>\n    <Disabled>False</Disabled>\n    <Path>C:\\FSUIPC7\\FSUIPC7.exe</Path>\n    <CommandLine>-auto</CommandLine>\n  </Launch.Addon>\n</SimBase.Document>");
        try
        {
            Assert.False(SimLaunch.IsEnabledIn(file));
            SimLaunch.Set(true, "C:\\Dev\\GlassLink\\config.json", file, "C:\\Program Files\\GlassLink\\GlassLink.exe");
            var text = File.ReadAllText(file);
            Assert.True(SimLaunch.IsEnabledIn(file));
            Assert.Contains("<Name>FSUIPC7</Name>", text);
            Assert.Contains("<CommandLine>-auto</CommandLine>", text);
            Assert.Contains("<Name>GlassLink DMC</Name>", text);
            Assert.Contains("--config \"C:\\Dev\\GlassLink\\config.json\" --with-sim", text);
            Assert.True(File.Exists(file + ".before-glasslink"));
            SimLaunch.Set(true, "C:\\Dev\\GlassLink\\config.json", file, "C:\\Program Files\\GlassLink\\GlassLink.exe");       // twice: still one entry
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), "GlassLink DMC"));
            SimLaunch.Set(false, "C:\\Dev\\GlassLink\\config.json", file, "GlassLink.exe");
            text = File.ReadAllText(file);
            Assert.False(SimLaunch.IsEnabledIn(file));
            Assert.DoesNotContain("GlassLink", text);
            Assert.Contains("<Name>FSUIPC7</Name>", text);
        }
        finally
        {
            File.Delete(file);
            File.Delete(file + ".before-glasslink");
        }
    }

    [Fact]
    public void Firmware_versions_compare_by_number()
    {
        Assert.True(Firmware.IsOutdated("0.3.0", "0.5.0"));
        Assert.False(Firmware.IsOutdated("0.5.0", "0.5.0"));
        Assert.False(Firmware.IsOutdated("0.10.0", "0.5.0"));
        Assert.False(Firmware.IsOutdated("0.5.0-dirty", "0.5.0"));
        Assert.False(Firmware.IsOutdated(null, "0.5.0"));
        Assert.Equal([1, 0, 0], Firmware.VersionTuple("1.0.0-rc2"));               // a pre-release suffix is not part of the number
        Assert.True(Firmware.IsOutdated("1.0.0-rc2", "1.0.1"));
        Assert.Throws<InvalidDataException>(() => Firmware.Load(Path.Combine(Path.GetTempPath(), "no-such-image.bin")));
    }

    [Fact]
    public void A_du_gets_the_image_built_for_its_chip_and_never_the_other()
    {
        // two images as ESP-IDF writes them: the header says which chip revisions they run on (#82)
        string Image(string folder, string name, ushort min, ushort max)
        {
            var app = new byte[10_000];
            app[0] = 0xE9;
            BitConverter.GetBytes(min).CopyTo(app, 15);                       // esp_image_header_t.min_chip_rev_full
            BitConverter.GetBytes(max).CopyTo(app, 17);                       // .max_chip_rev_full
            BitConverter.GetBytes(0xABCD5432u).CopyTo(app, 32);
            System.Text.Encoding.ASCII.GetBytes(Firmware.ProjectName).CopyTo(app, 32 + 48);
            File.WriteAllBytes(Path.Combine(folder, name), app);
            return Path.Combine(folder, name);
        }

        var folder = Directory.CreateTempSubdirectory("glasslink-chips").FullName;
        var v1 = Firmware.Load(Image(folder, "glasslink_du.bin", 100, 199));
        var v3 = Firmware.Load(Image(folder, "glasslink_du-p4v3.bin", 301, 399));
        Directory.Delete(folder, true);
        Assert.True(v1.Fits(103));                                           // the NANOs GlassLink was made on
        Assert.False(v1.Fits(302));                                          // an ESP32-P4NRW32X: its bootloader would refuse it
        Assert.True(v3.Fits(302));
        Assert.False(v3.Fits(103));
        Assert.True(v1.Fits(null));                                          // firmware before 0.11 does not say: only v1.x images existed
        Assert.False(v3.Fits(null));
        Assert.Equal(("v1.00-v1.99", "v3.01-v3.99", "v3.2"), (v1.ChipRange, v3.ChipRange, Firmware.ChipName(302)));

        DuInfo Info(string json) => DuInfo.From(System.Text.Json.JsonDocument.Parse(json).RootElement)!;
        Assert.Equal(302, Info("""{"fw":"0.11.0","chip_rev":302}""").ChipRevision);
        Assert.Null(Info("""{"fw":"0.10.0"}""").ChipRevision);
    }

    [Fact]
    public void A_signed_release_image_is_told_from_a_development_build_and_so_is_a_du_that_takes_only_signed_ones()
    {
        // an application image as the DMC checks it: header, descriptor with the project name
        var app = new byte[10_000];
        app[0] = 0xE9;
        BitConverter.GetBytes(0xABCD5432u).CopyTo(app, 32);
        System.Text.Encoding.ASCII.GetBytes("0.10.0").CopyTo(app, 32 + 16);
        System.Text.Encoding.ASCII.GetBytes(Firmware.ProjectName).CopyTo(app, 32 + 48);
        // espsecure sign_data --version 2: padded to whole 4 KB, then a sector that starts with magic 0xE7, version 2
        var signed = new byte[12_288 + 4096];
        app.CopyTo(signed, 0);
        (signed[12_288], signed[12_289]) = (0xE7, 0x02);

        var folder = Directory.CreateTempSubdirectory("glasslink-firmware").FullName;
        File.WriteAllBytes(Path.Combine(folder, "dev.bin"), app);
        File.WriteAllBytes(Path.Combine(folder, "release.bin"), signed);
        Assert.False(Firmware.Load(Path.Combine(folder, "dev.bin")).Signed);
        Assert.True(Firmware.Load(Path.Combine(folder, "release.bin")).Signed);
        Directory.Delete(folder, true);

        // INFO of a released build (sdkconfig.release) says it checks; older and development builds say nothing or 0
        DuInfo Info(string json) => DuInfo.From(System.Text.Json.JsonDocument.Parse(json).RootElement)!;
        Assert.True(Info("""{"fw":"0.10.0","signed":1}""").SignedUpdates);
        Assert.False(Info("""{"fw":"0.10.0","signed":0}""").SignedUpdates);
        Assert.False(Info("""{"fw":"0.9.0"}""").SignedUpdates);
    }
}
