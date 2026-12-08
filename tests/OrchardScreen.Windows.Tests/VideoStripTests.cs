using System.Diagnostics;
using FFmpeg.AutoGen;
using System.Net.Sockets;
using System.Net;
using System.Runtime.InteropServices;
using OrchardScreen.Client.Tests;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Rendering;
using OrchardScreen.Windows.Rendering;
using OrchardScreen.Windows.Video;
using Vortice.Direct3D;

namespace OrchardScreen.Windows.Tests;

public class VideoStripTests
{
    private static readonly (byte Y, byte U, byte V)[] Samples =
        [(16, 128, 128), (235, 128, 128), (81, 90, 240), (145, 54, 34)];

    [Fact]
    public void NewMediaReplacesGenerationZeroCanvasOnWarp()
    {
        RequireFFmpeg();
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var first = new MediaSession(IPAddress.Loopback, 0, 0);
        using var second = new MediaSession(IPAddress.Loopback, 0, 0);
        VideoCanvas? canvas = null;
        try
        {
            void Upload(MediaSession media, string file, int height)
            {
                using var decoder = new HevcDecoder(DecoderBackend.Software);
                var batch = new DecodedStripBatch(0, height, []);
                try
                {
                    foreach (var unit in ReadStrips(file))
                        batch.Pictures.Add(Assert.IsType<StripPicture>(VideoFeed.DecodePicture(decoder, unit, _ => { })));
                    Assert.True(VideoCanvas.Upload(gpu, batch, ref canvas, media: media));
                }
                finally { foreach (var strip in batch.Pictures) strip.Picture.Dispose(); }
            }
            Upload(first, "strips444.h265", 60);
            var old = canvas!.Y;
            Upload(second, "strips444-96x32.h265", 122);
            Assert.Equal(nint.Zero, old.NativePointer);
            Assert.Equal((96, 122), (canvas.Width, canvas.Height));
            Assert.Same(second, canvas.Media);
        }
        finally { canvas?.Dispose(); }
    }

    [Fact]
    public void FeedAcknowledgesEachDecodedPictureBeforePresentation()
    {
        RequireFFmpeg();
        using var decoder = new HevcDecoder(DecoderBackend.Software);
        var units = ReadStrips();
        var first = units[0];
        var second = units[1] with { Strip = first.Strip };
        var invalid = second with { Don = 2, Data = [] };
        var acknowledged = new List<VideoAccessUnit>();

        foreach (var unit in new[] { first, second })
        {
            var strip = VideoFeed.DecodePicture(decoder, unit, acknowledged.Add);
            using var picture = strip?.Picture;
            Assert.NotNull(picture);
        }
        Assert.Null(VideoFeed.DecodePicture(decoder, invalid, acknowledged.Add));
        Assert.Equal([first, second], acknowledged);
    }

    [Fact]
    public void ARecoveryGenerationReplacesTheVisibleStripsTogether()
    {
        RequireFFmpeg();
        using var decoder = new HevcDecoder(DecoderBackend.Software);
        using var strips = new DecodedStripBuffer(64, 60);
        var units = ReadStrips();
        StripPicture Decode(VideoAccessUnit unit) =>
            VideoFeed.DecodePicture(decoder, unit, _ => { })!.Value;

        for (int i = 0; i < units.Count - 1; i++)
        {
            Assert.Equal(StripUpdate.Buffered, strips.Add(0, Decode(units[i])));
            Assert.Empty(strips.Take(0));
        }
        Assert.Equal(StripUpdate.FirstCanvas, strips.Add(0, Decode(units[^1])));
        Assert.Empty(strips.Take(1));

        decoder.ResetReferences();
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(StripUpdate.Buffered, strips.Add(1, Decode(units[i])));
            Assert.Empty(strips.Take(1));
        }
        Assert.Equal(StripUpdate.FirstCanvas, strips.Add(1, Decode(units[3])));
        var batch = strips.Take(1);
        try { Assert.Equal(new[] { 0, 1, 2, 3 }, batch.Select(strip => strip.Strip).Order()); }
        finally { foreach (var strip in batch) strip.Picture.Dispose(); }

        // The Mac can send just one changed strip again once the refreshed screen is complete.
        Assert.Equal(StripUpdate.Published, strips.Add(1, Decode(units[0])));
        using var single = Assert.Single(strips.Take(1)).Picture;
    }

    [Fact]
    public void PicturesWithOneTimestampReachTheRendererTogether()
    {
        RequireFFmpeg();
        using var decoder = new HevcDecoder(DecoderBackend.Software);
        using var strips = new DecodedStripBuffer(64, 60);
        var units = ReadStrips();
        void Add(int index, uint timestamp) => strips.Add(0, VideoFeed.DecodePicture(
            decoder, units[index] with { RtpTimestamp = timestamp }, _ => { })!.Value);
        int[] Take(uint? expectedTimestamp = null)
        {
            var batch = strips.Take(0);
            try
            {
                if (expectedTimestamp is { } timestamp)
                    Assert.All(batch, p => Assert.Equal(timestamp, p.RtpTimestamp));
                return batch.Select(p => p.Strip).Order().ToArray();
            }
            finally { foreach (var p in batch) p.Picture.Dispose(); }
        }

        for (int i = 0; i < 4; i++) Add(i, 400);
        Assert.Equal([0, 1, 2, 3], Take());
        for (int i = 0; i < 3; i++)
        {
            Add(i, 800);
            Assert.Empty(Take()); // A render wake for other work must not consume half the frame.
        }
        Add(3, 800);
        Add(0, 1200); // The completed frame is waiting for a render permit.
        Assert.Equal([0, 1, 2, 3], Take(800));
        Assert.Empty(Take());

        // Motion stopped. The final single strip must be released even with no further packets.
        long due = Assert.IsType<long>(strips.ReleaseAt);
        Assert.False(strips.ReleaseIfDue(due - 1));
        Assert.True(strips.ReleaseIfDue(due));
        Assert.Equal([0], Take());
        Assert.False(strips.ReleaseIfDue(due));

        // The next local change should reach the screen immediately. Full motion resumes
        // grouping after observing a complete timestamp again.
        for (int i = 0; i < 4; i++)
        {
            Add(i, 1600);
            Assert.Equal([i], Take());
        }
        Add(0, 2000);
        Assert.Empty(Take());
        Add(1, 2400); // New source timestamp closes the previous partial update before timeout.
        Assert.Equal([0, 1], Take());
    }

    [Fact]
    public unsafe void RecoveryIdrUsesTheSessionsParameterSetsToRestartTheSharedDecoder()
    {
        RequireFFmpeg();
        using var decoder = new HevcDecoder(DecoderBackend.Software);
        var units = ReadStrips();
        foreach (var unit in units) { using var picture = decoder.Decode(unit); Assert.NotNull(picture); }
        decoder.ResetReferences();
        byte[] data = units[0].Data;
        int slice = Enumerable.Range(0, data.Length - 4).First(i =>
            data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1 && (data[i + 3] >> 1 & 63) < 32);
        units[0] = units[0] with { Data = data[slice..] };
        foreach (var unit in units)
        {
            using var picture = decoder.Decode(unit);
            Assert.NotNull(picture);
            Assert.Equal(Samples[unit.Strip].Y, *(byte*)picture.Plane(0));
        }
    }

    [Fact(Timeout = 10000)]
    public async Task UdpLossRequestsARefreshAndReplacesAllDecodedPixelsInTheSameSession()
    {
        RequireFFmpeg();
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        byte[] offer = media.CreateOffer();
        int keyOffset = 0x80 + Wire.U16(offer, 0x0a);
        byte[] videoKey = offer.AsSpan(keyOffset + 46, 46).ToArray();
        using var feedback = new SrtpReceiver(offer.AsSpan(keyOffset, 46));
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var feed = new VideoFeed(media, (64, 60), () =>
        {
            var stats = media.Snapshot.Transport;
            if (stats.CompletedRecoveries == 1) restored.TrySetResult();
            else if (stats.PictureAcksSent == 4) first.TrySetResult();
        }, backend: DecoderBackend.Software);
        media.Answered(Stopwatch.GetTimestamp());

        async Task Send(int strip, ushort seq, byte[] payload, bool marker = true) =>
            await peer.SendAsync(SrtpSender.Protect(videoKey, seq, 0, (uint)(100 + strip), payload, marker),
                media.LocalVideoEndPoint, ct);
        async Task WaitFeedback(Func<byte[], bool> expected)
        {
            while (true)
            {
                byte[] wire = (await peer.ReceiveAsync(ct)).Buffer;
                byte[] packet = Assert.IsType<byte[]>(feedback.UnprotectRtcp(wire));
                if (expected(packet)) return;
            }
        }
        var nals = FixtureNals();
        byte[] Slice(int i, byte don) => RtpSlice(nals, i, don);
        (byte Y, byte U, byte V)[] Pixels()
        {
            var batch = Assert.IsType<DecodedStripBatch>(feed.Take()).Pictures;
            try
            {
                return batch.OrderBy(s => s.Strip).Select(s =>
                    (Marshal.ReadByte(s.Picture.Plane(0)), Marshal.ReadByte(s.Picture.Plane(1)),
                     Marshal.ReadByte(s.Picture.Plane(2)))).ToArray();
            }
            finally { foreach (var s in batch) s.Picture.Dispose(); }
        }

        await Send(0, 0, RtpParameters(nals), marker: false);
        for (int i = 0; i < 4; i++) await Send(i, (ushort)(i == 0 ? 1 : 0), Slice(i, (byte)(10 + i)));
        await first.Task.WaitAsync(ct);
        Assert.Equal(Samples, Pixels());

        // Withhold the middle fragment, then deliver it after the receiver has requested a refresh.
        await Send(1, 1, [0x62, 1, 0x81, 0, 14, 11], marker: false);
        await Send(1, 3, [0x62, 1, 0x41, 0, 14, 33]);
        await WaitFeedback(p => p[1] == 192);
        await Send(1, 2, [0x62, 1, 0x01, 0, 14, 22], marker: false);

        // Restart with a bare base IDR and put two following P pictures on different strip SSRCs.
        await Send(0, 2, Slice(0, 20));
        await Send(2, 1, Slice(1, 21));
        await Send(1, 4, Slice(2, 22));
        await WaitFeedback(p => p[1] == 204 && Wire.U32(p, 8) == 5 && Wire.U32(p, 12) == 22);
        Assert.Null(feed.Take());
        await Send(3, 1, Slice(3, 23));
        await restored.Task.WaitAsync(ct);
        Assert.Equal([Samples[0], Samples[2], Samples[1], Samples[3]], Pixels());
        var result = media.Snapshot.Transport;
        Assert.Equal(1, result.RecoveryAttempts);
        Assert.Equal(1, result.CompletedRecoveries);
        Assert.Equal(1, result.ReorderedPackets);
        Assert.Equal(0, result.MissingPackets);
        Assert.Equal(8, result.PictureAcksSent);
        Assert.Equal(MediaState.Active, media.State);
    }

    [Fact(Timeout = 15000)]
    public async Task LateUploadFailureAfterTheNewIdrRestartsSoftwareOnAnotherBaseIdr()
    {
        RequireFFmpeg();
        RequireCudaDevice();
        var ct = TestContext.Current.CancellationToken;
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        byte[] offer = media.CreateOffer();
        int start = 0x80 + Wire.U16(offer, 0x0a);
        byte[] key = offer.AsSpan(start + 46, 46).ToArray();
        using var feedback = new SrtpReceiver(offer.AsSpan(start, 46));
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        using var published = new SemaphoreSlim(0);
        using var feed = new VideoFeed(media, (64, 60), () => published.Release());
        using var gpu = new FrameRenderer(DriverType.Hardware, preferNvdecAdapter: true);
        var nals = FixtureNals("strips444-crop64.h265");
        var seq = new ushort[4];
        media.Answered(Stopwatch.GetTimestamp(), 100);

        async Task Send(int strip, byte[] payload, bool marker = true) =>
            await peer.SendAsync(SrtpSender.Protect(key, seq[strip]++, 0, (uint)(100 + strip), payload, marker),
                media.LocalVideoEndPoint, ct);
        async Task WaitFeedback(Func<byte[], bool> expected)
        {
            while (true)
            {
                byte[] wire = (await peer.ReceiveAsync(ct)).Buffer;
                if (feedback.UnprotectRtcp(wire) is { } packet && expected(packet)) return;
            }
        }
        async Task<byte[]> ReadCanvas(int generation, bool hardware)
        {
            await published.WaitAsync(ct);
            var batch = Assert.IsType<DecodedStripBatch>(feed.Take());
            VideoCanvas? canvas = null;
            try
            {
                Assert.Equal(generation, batch.Generation);
                Assert.Equal(4, batch.Pictures.Count);
                Assert.All(batch.Pictures, s => Assert.Equal(hardware, s.Picture.IsHardware));
                Assert.True(VideoCanvas.Upload(gpu, batch, ref canvas));
                var view = Viewport.Create(new(64, 60, 1, 1), 64, 60, ScaleMode.Actual, 0, 0);
                return RenderTests.ReadPixels(gpu, view, target => gpu.DrawYuv(target, canvas!, view));
            }
            finally
            {
                canvas?.Dispose();
                foreach (var strip in batch.Pictures) strip.Picture.Dispose();
            }
        }

        await Send(0, RtpParameters(nals), marker: false);
        for (int i = 0; i < 4; i++) await Send(i, RtpSlice(nals, i, (byte)(10 + i)));
        byte[] original = await ReadCanvas(0, hardware: true);
        media.RequestVideoRecovery(0);
        await WaitFeedback(p => p[1] == 192);
        await Send(0, RtpSlice(nals, 0, 20));
        await WaitFeedback(p => p[1] == 204 && Wire.U32(p, 8) == 5 && Wire.U32(p, 12) == 20);

        // NVDEC owns generation one's references already. The render error names generation zero.
        feed.RequestSoftwareFallback(0, "Delayed interop failure");
        byte[] sets = RtpParameters(nals);
        sets[3] = 21;
        await Send(1, sets, marker: false);
        await Send(1, RtpSlice(nals, 1, 21));
        await WaitFeedback(p => p[1] == 192);
        Assert.Equal(2, media.VideoGeneration);
        Assert.Equal(5, media.Snapshot.Transport.PictureAcksSent);
        Assert.Null(feed.Take());

        // This base IDR omits its parameter sets. The receiver prepends the cached sets.
        for (int i = 0; i < 4; i++) await Send(i, RtpSlice(nals, i, (byte)(30 + i)));
        Assert.Equal(original, await ReadCanvas(2, hardware: false));
        Assert.Equal(1, media.Snapshot.Transport.CompletedRecoveries);
        Assert.Equal(MediaState.Active, media.State);
    }

    [Theory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReofferKeepsTheOldCanvasUntilAllStripsOfTheNewSizeCanBePresented(bool nvdec)
    {
        RequireFFmpeg();
        var ct = TestContext.Current.CancellationToken;
        if (nvdec) RequireCudaDevice();
        using var gpu = new FrameRenderer(nvdec ? DriverType.Hardware : DriverType.Warp, preferNvdecAdapter: nvdec);
        using var media = new MediaSession(IPAddress.Loopback, 0, 0);
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        using var published = new SemaphoreSlim(0);
        using var feed = new VideoFeed(media, (64, 60), () => published.Release(),
            backend: nvdec ? DecoderBackend.Nvdec : DecoderBackend.Software);
        byte[] offer = media.CreateOffer();
        uint source = 100;
        var nals = FixtureNals(nvdec ? "strips444-crop64.h265" : "strips444.h265");
        media.Answered(Stopwatch.GetTimestamp(), source);
        VideoCanvas? canvas = null;

        byte[] Key(bool outgoing)
        {
            int start = 0x80 + Wire.U16(offer, 0x0a) + (outgoing ? 0 : 46);
            return offer.AsSpan(start, 46).ToArray();
        }
        async Task Send(int strip)
        {
            if (strip == 0)
                await peer.SendAsync(SrtpSender.Protect(Key(false), 0, 0, source, RtpParameters(nals)),
                    media.LocalVideoEndPoint, ct);
            byte[] slice = RtpSlice(nals, strip, (byte)(10 + strip));
            await peer.SendAsync(SrtpSender.Protect(Key(false), (ushort)(strip == 0 ? 1 : 0), 0,
                source + (uint)strip, slice, marker: true), media.LocalVideoEndPoint, ct);
        }
        async Task Upload()
        {
            await published.WaitAsync(ct);
            var batch = Assert.IsType<DecodedStripBatch>(feed.Take());
            try { Assert.True(VideoCanvas.Upload(gpu, batch, ref canvas)); }
            finally { foreach (var strip in batch.Pictures) strip.Picture.Dispose(); }
        }
        byte[] Pixels()
        {
            Assert.NotNull(canvas);
            var viewport = Viewport.Create(new(canvas.Width, canvas.Height, 1, 1),
                canvas.Width, canvas.Height, ScaleMode.Actual, 0, 0);
            return RenderTests.ReadPixels(gpu, viewport, target => gpu.DrawYuv(target, canvas, viewport));
        }

        try
        {
            for (int i = 0; i < 4; i++) await Send(i);
            await Upload();
            byte[] original = Pixels();
            Assert.Equal((64, 60), (canvas!.Width, canvas.Height));
            Assert.Equal((byte)16, original[0]);
            Assert.Equal((byte)235, original[64 * 16 * 4]);

            var combined = new DisplayLayout(80, 61, 160, 122, uint.MaxValue, 0,
                new DisplayInfo[] { new(81, new(0, 0, 48, 61), new(0, 0, 96, 122), 1), new(89, new(48, 0, 32, 30), new(96, 0, 64, 60), 0) });
            offer = Assert.IsType<byte[]>(media.BeginReoffer(combined.SessionRegion(81, null).PixelSize));
            nals = FixtureNals(nvdec ? "strips444-crop96.h265" : "strips444-96x32.h265");
            source = 200;
            media.Answered(Stopwatch.GetTimestamp(), source);
            using var feedback = new SrtpReceiver(Key(true));
            for (int i = 0; i < 3; i++) await Send(i);
            // Wait until the new decoder has acknowledged the third strip.
            while (true)
            {
                byte[] wire = (await peer.ReceiveAsync(ct)).Buffer;
                var packet = feedback.UnprotectRtcp(wire);
                if (packet is { Length: >= 16 } && packet[1] == 204 && Wire.U32(packet, 12) == 12) break;
            }
            Assert.Null(feed.Take());
            Assert.Equal(original, Pixels());

            var previousPlanes = new[] { canvas.Y, canvas.U, canvas.V };
            await Send(3);
            await Upload();
            Assert.All(previousPlanes, plane => Assert.Equal(nint.Zero, plane.NativePointer));
            Assert.Equal((96, 122), (canvas.Width, canvas.Height));
            var next = Pixels();
            for (int y = 0; y < canvas.Height; y++)
            {
                byte luma = (byte)(64 + (y / 32) * 40);
                for (int x = 0; x < canvas.Width; x++)
                {
                    int p = (y * canvas.Width + x) * 4;
                    Assert.Equal(new byte[] { luma, luma, luma, 255 }, next.AsSpan(p, 4).ToArray());
                }
            }
            Assert.Equal(MediaState.Active, media.State);
        }
        finally { canvas?.Dispose(); }
    }

    [Fact]
    public void NvdecAndSoftwareRenderIdentical444Pixels()
    {
        RequireFFmpeg();
        RequireCudaDevice();
        using var gpu = new FrameRenderer(DriverType.Hardware, preferNvdecAdapter: true);
        byte[] Render(DecoderBackend backend)
        {
            using var decoder = new HevcDecoder(backend);
            var batch = new DecodedStripBatch(0, 60, []);
            VideoCanvas? canvas = null;
            try
            {
                foreach (var unit in ReadStrips("strips444-crop64.h265"))
                {
                    var strip = VideoFeed.DecodePicture(decoder, unit, _ => { });
                    batch.Pictures.Add(Assert.IsType<StripPicture>(strip));
                }
                Assert.Equal(backend, decoder.Backend);
                Assert.True(VideoCanvas.Upload(gpu, batch, ref canvas));
                Assert.NotNull(canvas);
                var view = Viewport.Create(new(64, 60, 1, 1), 64, 60, ScaleMode.Actual, 0, 0);
                return RenderTests.ReadPixels(gpu, view, target => gpu.DrawYuv(target, canvas, view));
            }
            finally
            {
                canvas?.Dispose();
                foreach (var strip in batch.Pictures) strip.Picture.Dispose();
            }
        }

        Assert.Equal(Render(DecoderBackend.Software), Render(DecoderBackend.Nvdec));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public unsafe void UploadSelectsTheCompatiblePathAndReleasesEveryCudaDeviceReference(bool compatible)
    {
        RequireFFmpeg();
        RequireCudaDevice();
        using var gpu = new FrameRenderer(compatible ? DriverType.Hardware : DriverType.Warp, preferNvdecAdapter: compatible);
        var batch = new DecodedStripBatch(0, 60, []);
        AVBufferRef* device = null;
        VideoCanvas? canvas = null;
        try
        {
            try
            {
                using var decoder = new HevcDecoder();
                foreach (var unit in ReadStrips("strips444-crop64.h265"))
                    batch.Pictures.Add(Assert.IsType<StripPicture>(VideoFeed.DecodePicture(decoder, unit, _ => { })));
                Assert.Equal(DecoderBackend.Nvdec, decoder.Backend);
                device = ffmpeg.av_buffer_ref(batch.Pictures[0].Picture.HardwareFrames->device_ref);
                Assert.True(device != null);
                Assert.True(VideoCanvas.Upload(gpu, batch, ref canvas, decoder.UseSoftware));
                Assert.Equal(compatible ? DecoderBackend.Nvdec : DecoderBackend.Software, decoder.Backend);
                Assert.Equal(compatible, decoder.FallbackReason is null);
                Assert.NotNull(canvas);
                var view = Viewport.Create(new(64, 60, 1, 1), 64, 60, ScaleMode.Actual, 0, 0);
                var pixels = RenderTests.ReadPixels(gpu, view, target => gpu.DrawYuv(target, canvas, view));
                Assert.Equal((byte)16, pixels[0]);
                Assert.Equal((byte)235, pixels[16 * 64 * 4]);
                using var media = new MediaSession(IPAddress.Loopback, 0, 0);
                media.CreateOffer();
                media.Answered(Stopwatch.GetTimestamp());
                RenderLoop.ReleaseVideoOnDeviceReset(ref canvas, consumedVideo: true, media.Stop);
                Assert.Null(canvas);
                Assert.Equal(MediaEndReason.GraphicsDeviceReset, media.EndReason);
            }
            finally
            {
                canvas?.Dispose();
                foreach (var strip in batch.Pictures) strip.Picture.Dispose();
            }
            Assert.Equal(1, ffmpeg.av_buffer_get_ref_count(device));
        }
        finally { ffmpeg.av_buffer_unref(&device); }
    }

    [Fact]
    public void UnavailableCudaDeviceStartsSoftwareAndDecodesTheFirstIdr()
    {
        RequireFFmpeg();
        using var decoder = new HevcDecoder(DecoderBackend.Auto, cudaDevice: "99999");
        using var frame = decoder.Decode(ReadStrips()[0]);
        Assert.NotNull(frame);
        Assert.Equal(DecoderBackend.Software, decoder.Backend);
        Assert.NotNull(decoder.FallbackReason);
    }

    [Fact]
    public void NvdecFailureBetweenIdrsRecoversOnSoftware()
    {
        RequireFFmpeg();
        RequireCudaDevice();
        using var decoder = new HevcDecoder();
        var units = ReadStrips("strips444-crop64.h265");
        using var first = decoder.Decode(units[0]);
        Assert.NotNull(first);
        Assert.Equal(DecoderBackend.Nvdec, decoder.Backend);
        Assert.Null(decoder.Decode(units[1] with { Data = [0x11, 0x22, 0x33] }));
        Assert.Equal(DecoderBackend.Software, decoder.Backend);
        Assert.NotNull(decoder.FallbackReason);

        decoder.ResetReferences();
        foreach (var unit in units)
        {
            using var frame = decoder.Decode(unit);
            Assert.NotNull(frame);
        }
        Assert.Equal(DecoderBackend.Software, decoder.Backend);
    }

    private static unsafe void RequireCudaDevice()
    {
        FFmpegLibrary.Initialize();
        AVBufferRef* device = null;
        int result = ffmpeg.av_hwdevice_ctx_create(&device, AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA, null, null, 0);
        ffmpeg.av_buffer_unref(&device);
        if (result < 0) Assert.Skip($"A CUDA device is required ({result}).");
    }

    [Fact]
    public unsafe void DecodeReturnsEachLossless444StripImmediately()
    {
        RequireFFmpeg();
        using var decoder = new HevcDecoder(DecoderBackend.Software);
        foreach (var au in ReadStrips())
        {
            using var picture = decoder.Decode(au);
            Assert.NotNull(picture);
            Assert.Equal((64, 16), (picture.Width, picture.Height));
            var (y, u, v) = Samples[au.Strip];
            byte[] expected = [y, u, v];
            for (int plane = 0; plane < 3; plane++)
            {
                int pitch = picture.LineSize(plane);
                for (int row = 0; row < picture.Height; row++)
                {
                    var pixels = new ReadOnlySpan<byte>((byte*)picture.Plane(plane) + row * pitch, picture.Width);
                    Assert.False(pixels.ContainsAnyExcept(expected[plane]),
                        $"Unexpected sample in strip {au.Strip}, plane {plane}, row {row}.");
                }
            }
        }
        Assert.Equal(0, decoder.Errors);
    }

    [Fact]
    public void WarpInterpolatesHevcWhenBackingPixelsOutnumberVideoPixels()
    {
        RequireFFmpeg();
        using var decoder = new HevcDecoder(DecoderBackend.Software);
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var canvas = new VideoCanvas();
        canvas.Resize(gpu, 64, 60, 16);
        foreach (var unit in ReadStrips())
        {
            using var picture = decoder.Decode(unit);
            Assert.NotNull(picture);
            Assert.True(canvas.Apply(gpu, unit.Strip, picture));
        }

        // Actual size is 1:1 with the Mac's backing pixels; each decoded video pixel spans 2×2.
        var view = Viewport.Create(new(128, 120, 1, 1), 128, 120, ScaleMode.Actual, 0, 0);
        byte[] image = RenderTests.ReadPixels(gpu, view, target => gpu.DrawYuv(target, canvas, view));
        // At the neutral grey boundary (16 → 235), the two central samples are 25% and 75% across.
        foreach (var (row, expected) in new[] { (30, 16), (31, 71), (32, 180), (33, 235) })
            for (int channel = 0; channel < 3; channel++)
                Assert.InRange((int)image[(row * 128 + 64) * 4 + channel], expected - 1, expected + 1);
    }

    [Fact]
    public void WarpRendersClippedStripsInFullRangeBt709()
    {
        RequireFFmpeg();
        using var decoder = new HevcDecoder(DecoderBackend.Software);
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var canvas = new VideoCanvas();
        canvas.Resize(gpu, 64, 60, 16);
        var view = Viewport.Create(new(64, 60, 1, 1), 64, 60, ScaleMode.Actual, 0, 0);
        byte[] Draw(Viewport viewport) =>
            RenderTests.ReadPixels(gpu, viewport, target => gpu.DrawYuv(target, canvas, viewport));

        foreach (var au in ReadStrips())
        {
            Assert.False(canvas.Complete);
            using var picture = decoder.Decode(au);
            Assert.NotNull(picture);
            Assert.True(canvas.Apply(gpu, au.Strip, picture));
            Assert.True(canvas.Apply(gpu, 4, picture)); // This strip lies entirely below row 59.
        }
        Assert.True(canvas.Complete);
        var image = Draw(view);
        for (int row = 0; row < 60; row++)
        {
            var (y, u, v) = Samples[row / 16];
            int cb = u - 128, cr = v - 128;
            byte Channel(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
            byte b = Channel(y + 1.8556 * cb), g = Channel(y - 0.187324 * cb - 0.468124 * cr);
            byte r = Channel(y + 1.5748 * cr);
            for (int x = 0; x < 64; x++)
            {
                int offset = (row * 64 + x) * 4;
                Assert.InRange(Math.Abs(image[offset] - b), 0, 1);
                Assert.InRange(Math.Abs(image[offset + 1] - g), 0, 1);
                Assert.InRange(Math.Abs(image[offset + 2] - r), 0, 1);
                Assert.Equal((byte)255, image[offset + 3]);
            }
        }

        // Make the four cropped rows observable as a black border around the same viewport.
        var bordered = Draw(view with { Surface = new(64, 64, 1, 1) });
        Assert.Equal(image, bordered[..image.Length]);
        AssertBlack(bordered.AsSpan(image.Length));
        Assert.Equal(0, decoder.Errors);
    }

    private static void AssertBlack(ReadOnlySpan<byte> image)
    {
        for (int i = 0; i < image.Length; i += 4)
            Assert.True(image[i] == 0 && image[i + 1] == 0 && image[i + 2] == 0 && image[i + 3] == 255,
                $"Expected opaque black at pixel {i / 4}.");
    }

    private static byte[] RtpParameters(List<byte[]> nals)
    {
        var parameters = new List<byte> { 0x60, 1, 0, 10 };
        foreach (var nal in nals.Take(3))
        {
            parameters.Add((byte)(nal.Length >> 8));
            parameters.Add((byte)nal.Length);
            parameters.AddRange(nal);
        }
        return parameters.ToArray();
    }

    private static byte[] RtpSlice(List<byte[]> nals, int strip, byte don)
    {
        var nal = nals[strip + 3]; // VPS, SPS, PPS precede the four slices.
        return [nal[0], nal[1], 0, don, .. nal.AsSpan(2)];
    }

    private static List<byte[]> FixtureNals(string file = "strips444.h265")
    {
        var data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", file));
        var nals = new List<byte[]>();
        int offset = -1;
        for (int i = 0; i + 4 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
            int start = i > 0 && data[i - 1] == 0 ? i - 1 : i;
            if (offset >= 0) nals.Add(data[offset..start]);
            offset = i + 3;
            i += 2;
        }
        nals.Add(data[offset..]);
        return nals;
    }

    private static List<VideoAccessUnit> ReadStrips(string file = "strips444.h265")
    {
        // This fixture has one slice per picture. Keep leading parameter sets in the first AU.
        var units = new List<VideoAccessUnit>();
        var accessUnit = new List<byte>();
        foreach (var nal in FixtureNals(file))
        {
            accessUnit.AddRange(new byte[] { 0, 0, 0, 1 });
            accessUnit.AddRange(nal);
            int type = (nal[0] >> 1) & 63;
            if (type >= 32) continue;
            int strip = units.Count;
            units.Add(new(strip, (uint)strip, (ushort)strip, type is >= 16 and <= 23, 0, accessUnit.ToArray()));
            accessUnit.Clear();
        }
        Assert.Equal(Samples.Length, units.Count);
        return units;
    }

    private static void RequireFFmpeg()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Requires Windows and the FFmpeg DLLs.");
        // On Windows a missing DLL is a setup error, not a reason to skip: skipped decoder tests would pass CI silently.
        foreach (string dll in new[] { "avcodec-62.dll", "avutil-60.dll" })
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, dll)))
                Assert.Fail($"Missing {dll}. Run scripts/fetch-ffmpeg.ps1 before building the tests.");
    }
}
