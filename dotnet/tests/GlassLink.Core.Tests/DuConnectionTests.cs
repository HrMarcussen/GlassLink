using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Text;
using GlassLink.Core.Du;
using GlassLink.Core.Protocol;
using GlassLink.Core.Usb;

namespace GlassLink.Core.Tests;

/// <summary>An in-process DU: answers GET_INFO, sends READY after every FRAME, acknowledges updates.</summary>
internal sealed class FakeDu : IDuTransport
{
    private readonly BlockingCollection<byte[]> _toHost = new();
    private readonly MessageReader _fromHost = new();
    public readonly List<Message> Received = [];
    public readonly MemoryStream Flashed = new();
    public bool AnswerInfo = true;
    public bool AutoReady = true;                        // false: a picture stays "being drawn" until SendReady
    public string InfoJson = "{\"fw\":\"0.5.0\",\"build\":\"abc1234\",\"hw\":\"fake\",\"panel\":[768,768],\"mode\":3,\"caps\":[\"mode\",\"tiles\"],\"slot\":\"ota_0\",\"uptime_s\":5}";
    public int OtaFailAtChunk = -1;
    private int _otaChunks;

    public string Serial => "aabbccddeeff001122334455";

    public string Description => "fake DU";

    public FakeDu(byte[]? staleBytes = null)
    {
        if (staleBytes is not null)
        {
            _toHost.Add(staleBytes);
        }

        _toHost.Add(Wire.Pack(MessageType.Ready));
    }

    private volatile bool _unplugged;

    /// <summary>Pulls the cable: the next read fails like a real transport's does.</summary>
    public void Unplug() => _unplugged = true;

    public byte[]? ReadChunk(int timeoutMs)
    {
        if (_unplugged)
        {
            throw new IOException("device not connected");
        }

        return _toHost.TryTake(out var chunk, Math.Min(timeoutMs, 50)) ? chunk : null;
    }

    private readonly object _writeGate = new();

    public void Write(ReadOnlySpan<byte> data)
    {
        lock (_writeGate)                   // like the real transport: commands come from several threads
        {
            Handle(_fromHost.Feed(data));
        }
    }

    private void Handle(IReadOnlyList<Message> messages)
    {
        foreach (var m in messages)
        {
            lock (Received)
            {
                Received.Add(m);
            }

            switch (m.Type)
            {
                case MessageType.GetInfo when AnswerInfo:
                    _toHost.Add(Wire.Pack(MessageType.Info, Encoding.UTF8.GetBytes(InfoJson)));
                    _toHost.Add(Wire.Pack(MessageType.Ready));   // like the firmware: INFO, then READY (main.c)
                    break;
                case MessageType.Frame:
                case MessageType.Tile:                       // a tile is answered like a frame
                    if (AutoReady)
                    {
                        _toHost.Add(Wire.Pack(MessageType.Ready, seq: m.Seq));
                    }

                    break;
                case MessageType.Ping:
                    _toHost.Add(Wire.Pack(MessageType.Pong, arg: m.Arg));
                    break;
                case MessageType.OtaBegin:
                    _toHost.Add(Wire.Pack(MessageType.OtaProgress, arg: 0));
                    break;
                case MessageType.OtaData:
                    if (_otaChunks++ == OtaFailAtChunk)
                    {
                        _toHost.Add(Wire.Pack(MessageType.OtaResult, arg: 2));
                        break;
                    }

                    Flashed.Write(m.Payload.Span);
                    _toHost.Add(Wire.Pack(MessageType.OtaProgress, arg: (uint)Flashed.Length));
                    break;
                case MessageType.OtaEnd:
                    _toHost.Add(Wire.Pack(MessageType.OtaResult, arg: m.Arg == Crc32.HashToUInt32(Flashed.ToArray()) ? 0u : 4u));
                    break;
            }
        }
    }

    public void SendStats(string json) => _toHost.Add(Wire.Pack(MessageType.Stats, Encoding.UTF8.GetBytes(json)));

    public void SendInfo(string json) => _toHost.Add(Wire.Pack(MessageType.Info, Encoding.UTF8.GetBytes(json)));

    public void SendReady(uint seq = 0) => _toHost.Add(Wire.Pack(MessageType.Ready, seq: seq));

    public List<Message> Of(MessageType type)
    {
        lock (Received)
        {
            return Received.Where(m => m.Type == type).ToList();
        }
    }

    /// <summary>A copy of everything received so far, taken under the lock the connection's writer holds.</summary>
    public List<Message> All()
    {
        lock (Received)
        {
            return [.. Received];
        }
    }

    /// <summary>True once the host closed it (a real transport frees the device then).</summary>
    public volatile bool Disposed;

    /// <summary>For the manager's tests: the DU's previous connection was closed before this one was opened.</summary>
    public bool OpenedAfterPreviousClosed = true;

    public void Dispose() => Disposed = true;
}

public class DuConnectionTests
{
    private static void Until(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
        }

        Assert.True(condition(), "timed out");
    }

    [Fact]
    public void Sends_only_new_frames_one_per_ready()
    {
        var du = new FakeDu();
        var slot = new FrameSlot("pfd");
        using var conn = new DuConnection(du);
        conn.Start();
        conn.Source = slot;
        Until(() => conn.Info is not null);
        Assert.Equal("0.5.0", conn.Info!.Firmware);
        Assert.Equal((768, 768), (conn.Info.PanelWidth, conn.Info.PanelHeight));

        slot.Publish(new byte[] { 1 });
        Until(() => du.Of(MessageType.Frame).Count == 1);
        Thread.Sleep(80);                                           // nothing new: no resend although the DU is READY
        Assert.Single(du.Of(MessageType.Frame));

        slot.Publish(new byte[] { 2 });
        slot.Publish(new byte[] { 3 });                             // only the newest matters
        Until(() => du.Of(MessageType.Frame).Count >= 2);
        Thread.Sleep(80);
        var frames = du.Of(MessageType.Frame);
        Assert.Equal(3u, frames[^1].Seq);
        Assert.True(frames.Count <= 3);
        Assert.Equal(frames.Count, conn.FramesSent);
    }

    [Fact]
    public void A_newly_assigned_display_starts_from_its_own_newest_frame()
    {
        var du = new FakeDu();
        var pfd = new FrameSlot("pfd");
        var nd = new FrameSlot("nd");
        for (var i = 0; i < 50; i++)
        {
            pfd.Publish(new byte[] { 1 });
        }

        nd.Publish(new byte[] { 9 });                              // seq 1, far below what the DU already got from pfd
        using var conn = new DuConnection(du);
        conn.Start();
        conn.Source = pfd;
        Until(() => du.Of(MessageType.Frame).Count == 1);
        conn.Source = nd;
        Until(() => du.Of(MessageType.Frame).Count == 2);
        Assert.Equal(9, du.Of(MessageType.Frame)[1].Payload.Span[0]);
        Assert.Contains(du.Of(MessageType.SetAssigned), m => m.Arg == 1);
    }

    [Fact]
    public void The_DU_hears_every_2_s_what_it_shows_and_whether_the_sim_is_showing_it()
    {
        var du = new FakeDu();
        var pfd = new FrameSlot("pfd") { Title = "Captain PFD", Live = false };      // the sim is not running
        using var conn = new DuConnection(du) { Label = "DU1" };
        conn.Start();
        conn.Source = pfd;
        Until(() => du.Of(MessageType.SetAssigned).Any(m => m.Arg == 2));
        Assert.Equal("DU1\nCaptain PFD", du.Of(MessageType.SetAssigned).Last(m => m.Arg == 2).Text());

        pfd.Live = true;                                                           // its window is there again
        Until(() => du.Of(MessageType.SetAssigned).Any(m => m.Arg == 1));          // the next heartbeat says so
        var count = du.Of(MessageType.SetAssigned).Count;
        Until(() => du.Of(MessageType.SetAssigned).Count > count);                // and keeps coming (the DMC is there)

        conn.Close(sayBye: true);
        Assert.Single(du.Of(MessageType.Bye));
    }

    [Fact]
    public async Task The_goodbye_is_the_last_thing_a_DU_hears_no_picture_follows_it()
    {
        var du = new FakeDu();
        var pfd = new FrameSlot("pfd");
        var conn = new DuConnection(du);
        conn.Start();
        conn.Source = pfd;
        Until(() => conn.Info is not null);
        using var publishing = new CancellationTokenSource();
        var publisher = Task.Run(() =>                                // pictures keep coming while the DMC quits
        {
            while (!publishing.IsCancellationRequested)
            {
                pfd.Publish(new byte[] { 1 });
                Thread.Sleep(2);
            }
        });
        Until(() => du.Of(MessageType.Frame).Count > 5);
        conn.Close(sayBye: true);
        publishing.Cancel();
        await publisher;
        var all = du.All();
        Assert.Equal(MessageType.Bye, all[^1].Type);                 // an integrated DU's panel stays off (review CORE-4)
        Assert.False(conn.Alive);
    }

    [Fact]
    public void A_tile_that_moved_and_a_DU_that_restarted_get_the_newest_picture_again()
    {
        var du = new FakeDu();
        var pfd = new FrameSlot("pfd");
        using var conn = new DuConnection(du);
        conn.Start();
        Until(() => conn.Info is not null);
        pfd.Publish(new byte[] { 7 });
        conn.SetScreen(null, [new DuConnection.Tile(0, 0, 256, 256)], [pfd]);
        Until(() => du.Of(MessageType.Tile).Count == 1);
        conn.SetScreen(null, [new DuConnection.Tile(256, 0, 256, 256)], [pfd]);   // same tile count, another place
        Until(() => du.Of(MessageType.Tile).Count == 2);              // the DU cleared it: not black until pfd changes (review CORE-1)
        Assert.Equal(1u, du.Of(MessageType.Tile)[1].Seq);

        du.SendInfo(du.InfoJson.Replace("\"uptime_s\":5", "\"uptime_s\":1"));   // the DU restarted and introduced itself again
        Until(() => du.Of(MessageType.Tile).Count == 3);
        Assert.Equal(1u, du.Of(MessageType.Tile)[2].Seq);
    }

    [Fact]
    public void Layout_and_sources_change_in_one_step_and_a_single_display_goes_with_it()
    {
        var du = new FakeDu();
        var (pfd, nd) = (new FrameSlot("pfd"), new FrameSlot("nd"));
        using var conn = new DuConnection(du);
        conn.Start();
        conn.Source = pfd;
        Until(() => conn.Info is not null);
        conn.SetScreen(null, [new DuConnection.Tile(0, 0, 256, 256), new DuConnection.Tile(256, 0, 256, 256)], [nd, pfd]);
        Assert.Null(conn.Source);                                      // nothing of the single display behind the layout (review CORE-6)
        Assert.Equal([nd, pfd], conn.TileSources);                     // together with the layout, no step between (review CORE-5)
        Assert.Equal(2, conn.Layout.Count);
        var layouts = du.Of(MessageType.SetLayout).Count;
        conn.SetScreen(null, [new DuConnection.Tile(0, 0, 256, 256), new DuConnection.Tile(256, 0, 256, 256)], [pfd, nd]);
        Assert.Equal(layouts, du.Of(MessageType.SetLayout).Count);     // the same layout is not sent again
        conn.SetScreen(nd, [], []);
        Assert.Equal((nd, 0), (conn.Source, conn.Layout.Count));
    }

    [Fact]
    public void What_a_DU_says_about_itself_is_checked_and_a_failing_listener_does_not_drop_the_link()
    {
        static System.Text.Json.JsonElement J(string json) => System.Text.Json.JsonDocument.Parse(json).RootElement;
        Assert.Equal((0, 0), DuInfo.From(J("""{"panel":[100000,768]}""")) is { } huge ? (huge.PanelWidth, huge.PanelHeight) : (-1, -1));   // review CORE-3
        Assert.Equal((0, 0), DuInfo.From(J("""{"panel":[0,768]}""")) is { } none ? (none.PanelWidth, none.PanelHeight) : (-1, -1));
        Assert.Equal((1920, 1080), DuInfo.From(J("""{"panel":[1920,1080]}""")) is { } hd ? (hd.PanelWidth, hd.PanelHeight) : (-1, -1));

        var du = new FakeDu();
        var log = new List<string>();
        using var conn = new DuConnection(du, l => { lock (log) { log.Add(l); } });
        conn.InfoReceived += _ => throw new InvalidOperationException("the manager tripped");
        conn.Start();
        Until(() => conn.Info is not null);
        Thread.Sleep(100);
        Assert.True(conn.Alive);
        lock (log)
        {
            Assert.Contains(log, l => l.Contains("the manager tripped"));
        }
    }

    [Fact]
    public void Panel_power_is_a_state_sent_with_every_heartbeat_and_only_to_a_DU_that_has_the_switch()
    {
        var carrier = new FakeDu { InfoJson = """{"fw":"0.11.0","panel":[768,768],"caps":["mode","tiles","band","panel_power"]}""" };
        using var conn = new DuConnection(carrier);
        conn.Start();
        Until(() => carrier.Of(MessageType.SetPanelPower).Count > 0);
        Assert.Equal(1u, carrier.Of(MessageType.SetPanelPower)[0].Arg);           // on until the DMC knows better

        conn.PanelOn = false;                                                      // the cockpit's DU went dark
        Until(() => carrier.Of(MessageType.SetPanelPower).Any(m => m.Arg == 0));
        var count = carrier.Of(MessageType.SetPanelPower).Count;
        Until(() => carrier.Of(MessageType.SetPanelPower).Count > count, 4000);   // repeated: a restarted DU gets it back
        Assert.Equal(0u, carrier.Of(MessageType.SetPanelPower).Last().Arg);

        var plain = new FakeDu();                                                  // a NANO without a carrier board
        using var other = new DuConnection(plain) { PanelOn = false };
        other.Start();
        Until(() => plain.Of(MessageType.SetAssigned).Count >= 2, 4000);
        Assert.Empty(plain.Of(MessageType.SetPanelPower));                         // older firmware would take it as a broken header
    }

    [Fact]
    public void Survives_stale_bytes_and_a_lost_info_answer()
    {
        var stale = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        var du = new FakeDu(stale) { AnswerInfo = false };
        using var conn = new DuConnection(du);
        conn.Start();
        Thread.Sleep(300);
        Assert.Null(conn.Info);
        du.AnswerInfo = true;                                       // the retry after 2 s gets through
        Until(() => conn.Info is not null, 4000);
        Assert.True(conn.Resyncs >= 1);
        Assert.True(du.Of(MessageType.GetInfo).Count >= 2);
    }

    [Fact]
    public void Info_is_never_asked_with_a_picture_on_its_way_so_no_second_picture_follows_it()
    {
        var du = new FakeDu { AutoReady = false };
        var pfd = new FrameSlot("pfd");
        using var conn = new DuConnection(du) { Source = pfd };
        conn.Start();
        Until(() => conn.Info is not null);
        Thread.Sleep(300);                                            // the READY that follows the INFO is read too
        pfd.Publish(new byte[] { 1 });
        Until(() => du.Of(MessageType.Frame).Count == 1);             // the DU is drawing it: no READY yet
        var asked = du.Of(MessageType.GetInfo).Count;
        conn.AskInfo();                                               // the status page's "info"
        pfd.Publish(new byte[] { 2 });
        Thread.Sleep(400);
        Assert.Equal(asked, du.Of(MessageType.GetInfo).Count);        // held back: its READY would be a second credit
        Assert.Single(du.Of(MessageType.Frame));                      // and still one picture in flight

        du.SendReady(1);                                              // drawn: picture 2 goes, then the question waits again
        Until(() => du.Of(MessageType.Frame).Count == 2);
        du.SendReady(2);
        Until(() => du.Of(MessageType.GetInfo).Count == asked + 1);   // asked once nothing was on its way
    }

    [Fact]
    public void An_image_that_can_still_roll_back_is_asked_again_until_it_says_it_confirmed_itself()
    {
        var du = new FakeDu { InfoJson = """{"fw":"0.11.0","panel":[768,768],"slot":"ota_0","confirmed":0}""" };
        using var conn = new DuConnection(du) { ConfirmRecheckMs = 300 };
        conn.Start();
        Until(() => du.Of(MessageType.GetInfo).Count >= 2);          // asked again while it says "not confirmed"
        du.InfoJson = """{"fw":"0.11.0","panel":[768,768],"slot":"ota_0","confirmed":1}""";
        Until(() => conn.InfoJson is { } j && j.GetProperty("confirmed").GetInt32() == 1);
        var asked = du.Of(MessageType.GetInfo).Count;
        Thread.Sleep(800);
        Assert.Equal(asked, du.Of(MessageType.GetInfo).Count);       // confirmed: no more asking
    }

    [Fact]
    public void Ident_ping_and_brightness_reach_the_du()
    {
        var du = new FakeDu();
        using var conn = new DuConnection(du);
        conn.Start();
        conn.Ident("DU1", 30);
        conn.SetBrightness(140);
        conn.Ping();
        Until(() => conn.PingMs is not null);
        var ident = du.Of(MessageType.ShowIdent).Single();
        Assert.Equal(("DU1", 30u), (ident.Text(), ident.Arg));
        Assert.Equal(100u, du.Of(MessageType.SetBrightness).Single().Arg);
    }

    [Fact]
    public void Health_ignores_old_drops_and_reports_new_ones_and_slow_transfers()
    {
        var du = new FakeDu();
        using var conn = new DuConnection(du);
        conn.Start();
        conn.Source = new FrameSlot("pfd");
        du.SendStats("{\"fps\":20,\"decode_ms\":27,\"draw_ms\":0.1,\"rx_ms\":5,\"dropped\":7}");
        Until(() => conn.Stats is not null);
        Assert.Empty(conn.HealthReasons);                           // 7 drops from before this session are not news
        du.SendStats("{\"fps\":20,\"decode_ms\":27,\"draw_ms\":0.1,\"rx_ms\":22,\"dropped\":9}");
        Thread.Sleep(200);
        Assert.Empty(conn.HealthReasons);                           // one bad report is not a warning yet (no flicker)
        du.SendStats("{\"fps\":20,\"decode_ms\":27,\"draw_ms\":0.1,\"rx_ms\":22,\"dropped\":10}");
        Until(() => conn.HealthReasons.Count == 2);
        Assert.Contains("1 dropped", conn.HealthReasons);
        for (var i = 0; i < 2; i++)
        {
            du.SendStats("{\"fps\":20,\"decode_ms\":27,\"draw_ms\":0.1,\"rx_ms\":5,\"dropped\":10}");
        }

        Thread.Sleep(200);
        Assert.NotEmpty(conn.HealthReasons);                        // two good reports: still shown
        du.SendStats("{\"fps\":20,\"decode_ms\":27,\"draw_ms\":0.1,\"rx_ms\":5,\"dropped\":10}");
        Until(() => conn.HealthReasons.Count == 0);                 // the third clears it
    }

    /// <summary>A frame source that counts how often it is looked at: a busy loop shows as thousands of looks.</summary>
    private sealed class CountingSource(string name) : IFrameSource
    {
        public int Looks;

        public string Name { get; } = name;

        public Frame? Latest
        {
            get
            {
                Interlocked.Increment(ref Looks);
                return null;
            }
        }

        public Frame? WaitNewer(uint afterSeq, int timeoutMs)
        {
            Interlocked.Increment(ref Looks);
            Thread.Sleep(timeoutMs);
            return null;
        }
    }

    [Fact]
    public void Layout_changes_while_frames_flow_never_disconnect_or_mix_frames_into_tile_mode()
    {
        var du = new FakeDu();
        using var conn = new DuConnection(du);
        conn.Start();
        Until(() => conn.Info is not null);
        var (a, b, single) = (new FrameSlot("a"), new FrameSlot("b"), new FrameSlot("s"));
        using var stop = new CancellationTokenSource();
        var publisher = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                a.Publish(new byte[] { 1 });
                b.Publish(new byte[] { 2 });
                single.Publish(new byte[] { 3 });
                Thread.Sleep(1);
            }
        });
        publisher.Start();
        var two = new[] { new DuConnection.Tile(0, 0, 16, 16), new DuConnection.Tile(16, 0, 16, 16) };
        for (var round = 0; round < 150; round++)
        {
            switch (round % 3)
            {
                case 0:
                    conn.SetScreen(null, two, [a, b]);
                    break;
                case 1:
                    conn.SetScreen(null, [two[0]], [a]);            // shrinks while tile 2 may be in flight
                    break;
                default:
                    conn.SetScreen(single, [], []);
                    break;
            }

            Thread.Sleep(2);
        }

        stop.Cancel();
        publisher.Join();
        Assert.True(conn.Alive, conn.Error);
        var inTiles = false;
        foreach (var m in du.All())
        {
            if (m.Type == MessageType.SetLayout)
            {
                inTiles = m.Payload.Length > 0;
            }

            Assert.False(inTiles && m.Type == MessageType.Frame, "a plain FRAME after a SET_LAYOUT with tiles");
            Assert.False(!inTiles && m.Type == MessageType.Tile, "a TILE outside tile mode");
        }

        Assert.NotEmpty(du.Of(MessageType.Tile));
        Assert.NotEmpty(du.Of(MessageType.Frame));
    }

    [Fact]
    public void A_tile_without_a_picture_is_waited_on_not_polled()
    {
        var du = new FakeDu();
        using var conn = new DuConnection(du);
        conn.Start();
        Until(() => conn.Info is not null);
        var quiet = new CountingSource("quiet");
        conn.SetScreen(null, [new DuConnection.Tile(0, 0, 16, 16), new DuConnection.Tile(16, 0, 16, 16)], [quiet, null]);   // the last tile in the rotation has no display
        Thread.Sleep(500);
        Assert.InRange(quiet.Looks, 1, 400);                        // a busy loop looks hundreds of thousands of times
    }

    [Fact]
    public void Frames_larger_than_the_du_takes_are_skipped()
    {
        var du = new FakeDu();
        using var conn = new DuConnection(du);
        conn.Start();
        Until(() => conn.Info is not null);
        Assert.Equal(512 * 1024, conn.MaxFrame);                     // firmware that does not say: the old limit
        var slot = new FrameSlot("pfd");
        conn.Source = slot;
        slot.Publish(new byte[600 * 1024]);
        Until(() => conn.Oversize == 1);
        slot.Publish(new byte[] { 9 });
        Until(() => du.Of(MessageType.Frame).Count == 1);
        Assert.Equal(1, du.Of(MessageType.Frame)[0].Payload.Length);

        du.SendInfo("{\"fw\":\"0.6.0\",\"panel\":[1920,1080],\"mode\":4,\"max_frame\":1048576,\"caps\":[\"mode\",\"tiles\"]}");
        Until(() => conn.MaxFrame == 1024 * 1024);
    }

    [Fact]
    public void Odd_json_from_a_du_is_read_as_defaults()
    {
        var du = new FakeDu();
        using var conn = new DuConnection(du);
        conn.Start();
        Until(() => conn.Info is not null);
        du.SendInfo("{\"fw\":5,\"panel\":[\"a\",null],\"mode\":null,\"uptime_s\":\"x\",\"caps\":\"tiles\"}");
        du.SendStats("{\"fps\":\"fast\",\"dropped\":null,\"rx_ms\":[]}");
        Until(() => conn.Stats is not null && conn.Info?.Firmware == "");
        Assert.True(conn.Alive, conn.Error);
        Assert.Null(conn.Mode);
        Assert.False(conn.SupportsTiles);
        Assert.Equal(0, conn.Info!.PanelWidth);
    }

    [Fact]
    public void A_label_is_cut_to_the_dus_31_bytes_between_letters_not_inside_one()
    {
        Assert.Equal(new string('ø', 15), DuConnection.Utf8Prefix(new string('ø', 16), 31));      // 32 bytes: the 16th ø would be cut in half
        Assert.Equal("DU1", DuConnection.Utf8Prefix("DU1", 31));
        Assert.Equal(new string('a', 31), DuConnection.Utf8Prefix(new string('a', 40), 31));

        var du = new FakeDu();
        using var conn = new DuConnection(du);
        conn.Start();
        conn.Ident(new string('ø', 16), 5);
        Until(() => du.Of(MessageType.ShowIdent).Count == 1);
        var label = du.Of(MessageType.ShowIdent)[0].Payload;
        Assert.Equal(30, label.Length);
        Assert.DoesNotContain('�', Encoding.UTF8.GetString(label.Span));
    }

    [Fact]
    public void The_displays_names_are_cut_to_the_63_bytes_the_du_keeps_between_letters()
    {
        var du = new FakeDu();
        using var conn = new DuConnection(du) { Source = new FrameSlot("a") { Title = "x" + new string('ø', 40) } };
        conn.Start();
        Until(() => du.Of(MessageType.SetAssigned).Count > 0);
        Assert.Equal("\nx" + new string('ø', 31), du.Of(MessageType.SetAssigned)[^1].Text());       // 1 + 62 bytes, no half letter
    }

    /// <summary>A display whose state takes a moment to tell: a heartbeat caught in it overlaps what the user does.</summary>
    private sealed class SlowToTell(string name) : IFrameSource
    {
        public readonly ManualResetEventSlim Asked = new();

        public string Name { get; } = name;

        public bool Live
        {
            get
            {
                Asked.Set();
                Thread.Sleep(150);
                return true;
            }
        }

        public Frame? Latest => null;

        public Frame? WaitNewer(uint afterSeq, int timeoutMs)
        {
            Thread.Sleep(timeoutMs);
            return null;
        }
    }

    [Fact]
    public void A_heartbeat_never_tells_the_du_what_it_showed_before_a_change()
    {
        var du = new FakeDu();
        var slow = new SlowToTell("slow");
        using var conn = new DuConnection(du) { Source = slow };
        slow.Asked.Reset();
        conn.Start();                                                // its first SET_ASSIGNED is on its way, caught in Live
        Assert.True(slow.Asked.Wait(3000));
        conn.Source = null;                                          // the user takes the display off meanwhile
        Thread.Sleep(400);
        Assert.Equal(0u, du.Of(MessageType.SetAssigned)[^1].Arg);    // not "its pictures come" for the 2 s to the next one
    }

    [Fact]
    public void Firmware_update_transfers_the_image_and_checks_the_result()
    {
        var image = new byte[100_000];
        Random.Shared.NextBytes(image);
        var du = new FakeDu();
        using var conn = new DuConnection(du);
        conn.Start();
        conn.BeginUpdate(image);
        Until(() => conn.Ota.State is OtaState.Ok or OtaState.Error, 5000);
        Assert.Equal(OtaState.Ok, conn.Ota.State);
        Assert.Equal(image, du.Flashed.ToArray());
        Assert.Equal(4, du.Of(MessageType.OtaData).Count);         // 32 KiB chunks

        var failing = new FakeDu { OtaFailAtChunk = 1 };
        using var conn2 = new DuConnection(failing);
        conn2.Start();
        conn2.BeginUpdate(image);
        Until(() => conn2.Ota.State is OtaState.Ok or OtaState.Error, 5000);
        Assert.Equal(OtaState.Error, conn2.Ota.State);
        Assert.Contains("flash write failed", conn2.Ota.Message);
    }
}
