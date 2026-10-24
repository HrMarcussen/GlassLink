using GlassLink.Capture;
using GlassLink.Core.Du;
using TurboJpegWrapper;

namespace GlassLink.Core.Tests;

public class CaptureTests
{
    private static byte[] Picture(int w, int h)
    {
        var pixels = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((byte)(x * 255 / w), (byte)(y * 255 / h), (byte)((x + y) % 256), 255);
            }
        }

        return pixels;
    }

    [Fact]
    public void A_lighter_client_gets_a_smaller_picture_and_the_same_one_again_for_the_same_frame()
    {
        using var encoder = new JpegEncoder(85, true);
        var full = encoder.Encode(Picture(768, 768), 768, 768, 768 * 4);
        using var lighter = new Transcoder(384, 70);
        var small = lighter.Convert(full, 7, 768, 768);
        Assert.True(small.Length < full.Length / 2, $"{small.Length} of {full.Length} bytes");
        using var decoder = new TJDecompressor();
        decoder.Decompress(small.ToArray(), TJPixelFormat.BGRA, TJFlags.None, out var w, out var h, out _);
        Assert.Equal((384, 384), (w, h));
        Assert.True(lighter.Convert(full, 7, 768, 768).Span.SequenceEqual(small.Span));       // cached for the same sequence number

        using var passthrough = new Transcoder(1024, 0);                                        // fits already, no quality asked: as it is
        Assert.True(passthrough.Convert(full, 8, 768, 768).Span.SequenceEqual(full));
        Assert.False(Transcoder.Wanted(0, 0));
    }

    [Fact]
    public void A_band_puts_each_display_centred_in_its_box_from_raw_pixels_or_its_jpeg()
    {
        static byte[] Solid(int w, int h, byte b, byte g, byte r)
        {
            var px = new byte[w * h * 4];
            for (var i = 0; i < px.Length; i += 4)
            {
                (px[i], px[i + 1], px[i + 2], px[i + 3]) = (b, g, r, 255);
            }

            return px;
        }

        var raw = new FrameSlot("pfd");
        var jpegOnly = new FrameSlot("nd");
        using var encoder = new JpegEncoder(95);
        var band = new BandComposer("band", 128, 48, [new BandPart(raw, 0, 0, 48, 48), new BandPart(jpegOnly, 64, 0, 64, 48)]);
        Assert.True(raw.WantsPixels);
        raw.Publish(new byte[] { 1 }, 48, 48, Solid(48, 48, 0, 0, 255));      // the JPEG is junk: the pixels must be what is used
        jpegOnly.Publish(encoder.Encode(Solid(32, 32, 0, 255, 0), 32, 32, 32 * 4), 32, 32);
        byte[] pixels = [];
        var seq = 0u;
        var deadline = Environment.TickCount64 + 3000;
        using var decoder = new TurboJpegWrapper.TJDecompressor();
        while (Environment.TickCount64 < deadline)
        {
            if (band.WaitNewer(seq, 200) is not { } frame)
            {
                continue;
            }

            seq = frame.Seq;
            pixels = decoder.Decompress(frame.Jpeg.ToArray(), TurboJpegWrapper.TJPixelFormat.BGRA, TurboJpegWrapper.TJFlags.None, out var w, out var h, out _);
            Assert.Equal((128, 48), (w, h));
            if (pixels[(24 * 128 + 24) * 4 + 2] > 200 && pixels[(24 * 128 + 96) * 4 + 1] > 200)
            {
                break;                                               // both displays are in
            }
        }

        (int B, int G, int R) At(int x, int y) => (pixels[(y * 128 + x) * 4], pixels[(y * 128 + x) * 4 + 1], pixels[(y * 128 + x) * 4 + 2]);
        Assert.True(At(24, 24).R > 200 && At(24, 24).G < 60, $"red at 24,24: {At(24, 24)}");      // raw red in the first box
        Assert.True(At(96, 24).G > 200 && At(96, 24).R < 60, $"green at 96,24: {At(96, 24)}");    // green from the JPEG, centred in the second box (x 80..111)
        Assert.True(At(70, 24).G < 40 && At(120, 24).G < 40, "black around it");
        band.Dispose();
        Assert.False(raw.WantsPixels);
        band.Dispose();                                              // twice: no second release of the timer or the coders
        raw.Publish(new byte[] { 2 }, 48, 48, Solid(48, 48, 0, 0, 255));      // a display that publishes after the band is gone
        Assert.Null(band.WaitNewer(seq, 100));                       // nothing composed any more, nothing thrown (review CAP-5)
    }

    [Fact]
    public void A_picture_only_a_band_reads_gets_its_jpeg_only_when_someone_asks_and_only_once()
    {
        var slot = new FrameSlot("pfd");
        slot.AddPixelUser();                                         // a band reads it
        var encodes = 0;
        ReadOnlyMemory<byte> Encode(ReadOnlySpan<byte> pixels, (int Width, int Height) size)
        {
            encodes++;
            return new byte[] { pixels[0], (byte)size.Width };       // stands for a JPEG of exactly these pixels
        }

        slot.PublishLazy(Encode, 16, 16, Enumerable.Repeat((byte)7, 16 * 16 * 4).ToArray());
        var first = slot.Latest!;
        Assert.True(slot.ReadPixels(first.Seq, (px, size) => Assert.Equal((7, 16), (px[0], size.Width))));    // the band draws from the pixels
        Assert.Equal(0, encodes);                                    // and no JPEG was made for it
        Assert.False(first.Encoded);

        Assert.Equal(new byte[] { 7, 16 }, first.Jpeg.ToArray());   // a viewer, a snapshot or a DU showing it alone asks
        Assert.Equal(new byte[] { 7, 16 }, first.Jpeg.ToArray());
        Assert.Equal(1, encodes);                                    // made once, whoever asks

        slot.PublishLazy(Encode, 16, 16, Enumerable.Repeat((byte)9, 16 * 16 * 4).ToArray());
        slot.PublishLazy(Encode, 16, 16, Enumerable.Repeat((byte)11, 16 * 16 * 4).ToArray());
        Assert.Equal(3u, slot.Latest!.Seq);
        Assert.Equal(1, encodes);                                    // pictures nobody asked for cost nothing
        Assert.Equal(11, slot.Latest.Jpeg.Span[0]);
        slot.Publish(new byte[] { 1, 2, 3 });                        // a slot nobody reads raw: the JPEG comes ready
        Assert.True(slot.Latest!.Encoded);
    }

    [Fact]
    public void An_idle_display_asks_the_compositor_for_a_few_frames_a_second_not_the_full_rate()
    {
        var s = new GlassLink.Capture.CaptureSettings(40, 1, 5, 85, true, 0);
        Assert.Equal(40, GlassLink.Capture.DisplayCapture.CompositorFps(idle: false, s));
        Assert.Equal(4, GlassLink.Capture.DisplayCapture.CompositorFps(idle: true, s));      // not 40 callbacks to skip (review CAP-4)
        Assert.Equal(8, GlassLink.Capture.DisplayCapture.CompositorFps(idle: true, s with { IdleFps = 2 }));
        Assert.Equal(3, GlassLink.Capture.DisplayCapture.CompositorFps(idle: true, s with { Fps = 3 }));   // never above the full rate
    }

    [Fact]
    public async Task A_viewer_waits_for_the_next_picture_without_a_thread_and_stops_when_the_dmc_does()
    {
        var slot = new FrameSlot("pfd");
        var waiting = slot.WaitNewerAsync(0, 5000, CancellationToken.None);
        Assert.False(waiting.IsCompleted);                           // nothing yet: waits, no thread parked (review DMC-6)
        slot.Publish(new byte[] { 1 });
        Assert.Equal(1u, (await waiting.WaitAsync(TimeSpan.FromSeconds(2)))!.Seq);
        Assert.Equal(1u, (await slot.WaitNewerAsync(0, 10, CancellationToken.None))!.Seq);    // already there: at once
        Assert.Null(await slot.WaitNewerAsync(1, 50, CancellationToken.None));                // nothing newer within the time

        using var stopping = new CancellationTokenSource();
        var stopped = slot.WaitNewerAsync(1, 60_000, stopping.Token);
        stopping.Cancel();                                           // the DMC stops: a viewer does not hold it up (review DMC-10)
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.WaitAsync(TimeSpan.FromSeconds(2)));
    }
}
