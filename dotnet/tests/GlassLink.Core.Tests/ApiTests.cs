using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using GlassLink.Capture;
using GlassLink.Dmc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace GlassLink.Core.Tests;

/// <summary>The DMC's real web server on a port of its own, with everything behind it except what <c>DmcRuntime.Start</c>
/// starts: no DU, sim or X-Plane is looked for.</summary>
public sealed class ApiTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("glasslink-api").FullName;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private DmcRuntime _dmc = null!;
    private WebApplication _app = null!;
    private int _shutdowns;

    public async Task InitializeAsync()
    {
        File.WriteAllText(Path.Combine(_dir, "config.json"), """
            {"process":{"priority":"normal","affinity":[]},
             "displays":{"pfd":{"match":{"title":"nothing matches this 51c9"},"client_size":[64,64],"position":[2600,0]}},
             "modules":{"aabbccdd00112233":{"label":"DU9","display":"pfd"}}}
            """);
        _dmc = new DmcRuntime(Path.Combine(_dir, "config.json"));
        _dmc.Displays.StartAll();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.Use(RequestGuard.Middleware(() => false, _ => { }));
        _app.UseWebSockets();
        Api.Map(_app, _dmc, () => _shutdowns++);
        await _app.StartAsync();
        _http.BaseAddress = new Uri(_app.Urls.Single());
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _dmc.Dispose();
        Directory.Delete(_dir, true);
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static CancellationToken Soon => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private async Task<ClientWebSocket> Watch(string query = "")
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_http.BaseAddress!.Port}/ws/pfd{query}"), Soon);
        var hello = new byte[1024];
        await socket.ReceiveAsync(hello, Soon);
        return socket;
    }

    private static byte[] Jpeg(byte shade)
    {
        using var encoder = new JpegEncoder(85);
        var pixels = new byte[64 * 64 * 4];
        pixels.AsSpan().Fill(shade);
        return encoder.Encode(pixels, 64, 64, 256).ToArray();
    }

    [Fact]
    public async Task Streams_of_a_removed_display_end_also_when_one_of_that_name_is_added_again()
    {
        var slot = _dmc.Displays.Slot("pfd")!;
        slot.Publish(Jpeg(40), 64, 64);
        using var socket = await Watch();
        await socket.SendAsync("n"u8.ToArray(), WebSocketMessageType.Text, true, Soon);
        var buffer = new byte[65536];
        var first = await socket.ReceiveAsync(buffer, Soon);
        Assert.Equal(WebSocketMessageType.Binary, first.MessageType);
        await socket.SendAsync("n"u8.ToArray(), WebSocketMessageType.Text, true, Soon);       // waits for the next picture

        using var mjpeg = await _http.GetAsync("/stream/pfd", HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await mjpeg.Content.ReadAsStreamAsync();
        Assert.True(await stream.ReadAsync(buffer, Soon) > 0);

        (await _http.DeleteAsync("/displays/pfd")).EnsureSuccessStatusCode();
        (await _http.PostAsync("/displays", Body("""{"name":"pfd"}"""))).EnsureSuccessStatusCode();
        // both waited on the old display for ever: an open page showed its last picture until it was loaded again
        while ((await socket.ReceiveAsync(buffer, Soon)).MessageType != WebSocketMessageType.Close)
        {
        }

        Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);
        while (await stream.ReadAsync(buffer, Soon) > 0)                       // ends; Soon would throw
        {
        }
    }

    [Fact]
    public async Task A_viewer_skips_a_picture_whose_jpeg_could_not_be_made()
    {
        var slot = _dmc.Displays.Slot("pfd")!;
        slot.Publish(Array.Empty<byte>(), 64, 64);
        using var socket = await Watch("?max=64&quality=50");                 // re-encoded for this client: an empty picture threw there
        await socket.SendAsync("n"u8.ToArray(), WebSocketMessageType.Text, true, Soon);
        await Task.Delay(100);
        slot.Publish(Jpeg(90), 64, 64);
        var buffer = new byte[65536];
        var got = await socket.ReceiveAsync(buffer, Soon);
        Assert.Equal(WebSocketMessageType.Binary, got.MessageType);
        Assert.True(got.Count > 8);
        Assert.Equal(new byte[] { 0xff, 0xd8 }, buffer[8..10]);               // a JPEG after the 8 bytes of header
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, Soon);
    }

    [Fact]
    public async Task The_status_page_its_data_and_changes_work_over_http()
    {
        var status = JsonNode.Parse(await _http.GetStringAsync("/status"))!;
        Assert.Equal("DU9", status["modules"]!["aabbccdd00112233"]!["label"]!.GetValue<string>());
        Assert.False(status["modules"]!["aabbccdd00112233"]!["alive"]!.GetValue<bool>());
        Assert.NotNull(status["displays"]!["pfd"]);
        Assert.Contains("GlassLink", await _http.GetStringAsync("/"));
        Assert.Contains("<canvas", await _http.GetStringAsync("/view/pfd"));
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/view/nothing")).StatusCode);

        var wrong = await _http.PostAsync("/displays/pfd", Body("""{"client_size":[null,768]}"""));
        Assert.Equal((HttpStatusCode.BadRequest, "size must be two whole numbers"), (wrong.StatusCode, await wrong.Content.ReadAsStringAsync()));
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.PostAsync("/shutdown", new StringContent("{}"))).StatusCode);      // not said to be JSON

        var forgotten = await _http.DeleteAsync("/modules/AABBCCDD00112233");  // as printed on a label: the same DU
        Assert.Equal(HttpStatusCode.OK, forgotten.StatusCode);
        Assert.DoesNotContain("aabbccdd00112233", File.ReadAllText(Path.Combine(_dir, "config.json")));

        Assert.Equal(0, _shutdowns);
        (await _http.PostAsync("/shutdown", Body("{}"))).EnsureSuccessStatusCode();
        Assert.Equal(1, _shutdowns);
    }
}
