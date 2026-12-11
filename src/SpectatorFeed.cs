using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Godot;
using Mutex = System.Threading.Mutex;

namespace SpireDuel;

[StructLayout(LayoutKind.Sequential)]
internal record struct SpectatorGraphics(Vector2I WindowSize, Vector2I ContentSize,
    Window.ContentScaleModeEnum ScaleMode, Window.ContentScaleAspectEnum Aspect,
    Window.ContentScaleStretchEnum Stretch, float Scale, int Oversampling, float OversamplingOverride, int Msaa);

internal sealed class SpectatorFeed : IDisposable
{
    private const int SlotCount = 5;
    private const int BufferedFrames = 3;
    private const long FrameSizeOffset = sizeof(long);
    private const long FirstFrameOffset = FrameSizeOffset + sizeof(long);
    private const long RateOffset = FirstFrameOffset + sizeof(long);
    private const long WatchingOffset = RateOffset + sizeof(int);
    private const long GraphicsOffset = WatchingOffset + sizeof(int);
    private readonly string key;
    private readonly MemoryMappedFile share;
    private readonly MemoryMappedViewAccessor view;
    private readonly Mutex frameLock;
    private readonly Mutex[] pixelLocks = new Mutex[SlotCount];
    private readonly object captureLifetime = new();
    private volatile bool asyncUnavailable;
    private volatile bool disposed;
    private Rid captureTexture;
    private bool captureIsBgra;
    private Vector2I captureSize;
    private MemoryMappedFile? pixels;
    private MemoryMappedViewAccessor? pixelView;
    private Vector2I pixelSize;
    private byte[] readBuffer = Array.Empty<byte>();
    private long lastFrame;
    internal long PublishedFrames => view.ReadInt64(0);

    internal int FpsLimit
    {
        get => view.ReadInt32(RateOffset);
        set => view.Write(RateOffset, value);
    }

    internal bool Watching
    {
        get => view.ReadInt32(WatchingOffset) != 0;
        set => view.Write(WatchingOffset, value ? 1 : 0);
    }

    internal SpectatorFeed(string match)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(match).ToUpperInvariant()));
        key = @"Local\SpireDuel-" + Convert.ToHexString(hash);
        share = MemoryMappedFile.CreateOrOpen(key + "-spectator", GraphicsOffset + Marshal.SizeOf<SpectatorGraphics>());
        view = share.CreateViewAccessor();
        frameLock = new Mutex(false, key + "-lock");
        for (var slot = 0; slot < SlotCount; slot++) pixelLocks[slot] = new Mutex(false, $"{key}-slot-{slot}");
    }

    internal bool SetGraphics(SpectatorGraphics graphics)
    {
        if (!TryEnter(frameLock)) return false;
        try { view.Write(GraphicsOffset, ref graphics); }
        finally { frameLock.ReleaseMutex(); }
        return true;
    }

    internal SpectatorGraphics ReadGraphics()
    {
        if (!TryEnter(frameLock)) return default;
        try { view.Read(GraphicsOffset, out SpectatorGraphics graphics); return graphics; }
        finally { frameLock.ReleaseMutex(); }
    }

    internal void Capture(Window viewport)
    {
        var texture = viewport.GetTexture();
        if (!asyncUnavailable)
        {
            var textureId = texture.GetRid();
            RenderingServer.CallOnRenderThread(Callable.From(() => QueueReadback(textureId)));
            return;
        }

        using var image = texture.GetImage();
        if (image.IsEmpty()) return;
        if (image.GetFormat() != Image.Format.Rgba8) image.Convert(Image.Format.Rgba8);
        lock (captureLifetime)
            if (!disposed) Publish(image.GetSize(), image.GetData());
    }

    private void QueueReadback(Rid texture)
    {
        if (disposed || asyncUnavailable) return;
        var device = RenderingServer.GetRenderingDevice();
        if (device == null || RenderingServer.GetCurrentRenderingDriverName() == "d3d12")
        {
            asyncUnavailable = true;
            return;
        }
        var source = RenderingServer.TextureGetRdTexture(texture, false);
        if (!source.IsValid || !device.TextureIsValid(source)) return;
        if (source != captureTexture)
        {
            using var format = device.TextureGetFormat(source);
            if (format == null) return;
            captureTexture = source;
            captureSize = new Vector2I((int)format.Width, (int)format.Height);
            captureIsBgra = format.Format is RenderingDevice.DataFormat.B8G8R8A8Unorm or RenderingDevice.DataFormat.B8G8R8A8Srgb;
            if (!format.UsageBits.HasFlag(RenderingDevice.TextureUsageBits.CanCopyFromBit) ||
                (!captureIsBgra && format.Format is not (RenderingDevice.DataFormat.R8G8B8A8Unorm or RenderingDevice.DataFormat.R8G8B8A8Srgb)))
            {
                GD.Print($"[SpireDuel] Using synchronous spectator capture for {format.Format}");
                asyncUnavailable = true;
                return;
            }
            GD.Print($"[SpireDuel] Asynchronous spectator capture at {format.Width}x{format.Height}");
        }
        var size = captureSize;
        bool bgra = captureIsBgra;
        var error = device.TextureGetDataAsync(source, 0, Callable.From<byte[]>(data =>
        {
            lock (captureLifetime)
            {
                if (disposed || asyncUnavailable || !Watching) return;
                if (data.Length != ByteCount(size)) return;
                if (bgra)
                    for (int index = 0; index < data.Length; index += 4)
                        (data[index], data[index + 2]) = (data[index + 2], data[index]);
                Publish(size, data);
            }
        }));
        if (error != Error.Ok) asyncUnavailable = true;
    }

    private void Publish(Vector2I size, byte[] data)
    {
        int bytes = ByteCount(size);
        if (data.Length != bytes) return;
        if (size != pixelSize)
        {
            if (!TryEnter(frameLock)) return;
            try
            {
                OpenPixels(size);
                view.Write(0, 0L);
            }
            finally { frameLock.ReleaseMutex(); }
        }
        long frame = lastFrame + 1;
        int slot = (int)(frame % SlotCount);
        Mutex slotLock = pixelLocks[slot];
        if (!TryEnter(slotLock)) return;
        try { Marshal.Copy(data, 0, PixelAddress(pixelView!, bytes, slot), bytes); }
        finally { slotLock.ReleaseMutex(); }
        if (!TryEnter(frameLock, 2)) return;
        try
        {
            view.Write(FrameSizeOffset, ((long)size.Y << 32) | (uint)size.X);
            if (view.ReadInt64(0) == 0) view.Write(FirstFrameOffset, frame);
            view.Write(0, frame);
            lastFrame = frame;
        }
        finally { frameLock.ReleaseMutex(); }
    }

    internal Image? NextFrame()
    {
        long frame = view.ReadInt64(0);
        if (frame == 0 || frame == lastFrame || !TryEnter(frameLock)) return null;
        Mutex slotLock;
        MemoryMappedViewAccessor buffer;
        Vector2I size;
        int slot;
        try
        {
            frame = view.ReadInt64(0);
            if (frame == 0 || frame == lastFrame) return null;
            // GPU readbacks may finish together. Keep a short queue so each game
            // frame can present a new picture while the next readbacks are pending.
            long oldest = Math.Max(view.ReadInt64(FirstFrameOffset), frame - BufferedFrames);
            frame = Math.Max(lastFrame + 1, oldest);
            long packed = view.ReadInt64(FrameSizeOffset);
            size = new Vector2I(unchecked((int)packed), (int)(packed >> 32));
            buffer = OpenPixels(size);
            slot = (int)(frame % SlotCount);
            slotLock = pixelLocks[slot];
            if (!TryEnter(slotLock)) return null;
        }
        finally { frameLock.ReleaseMutex(); }
        try
        {
            int bytes = ByteCount(size);
            if (readBuffer.Length != bytes) readBuffer = new byte[bytes];
            Marshal.Copy(PixelAddress(buffer, bytes, slot), readBuffer, 0, bytes);
            lastFrame = frame;
        }
        finally { slotLock.ReleaseMutex(); }
        return Image.CreateFromData(size.X, size.Y, false, Image.Format.Rgba8, readBuffer);
    }

    private static int ByteCount(Vector2I size) => checked(size.X * size.Y * 4);

    private static IntPtr PixelAddress(MemoryMappedViewAccessor pixels, int bytes, int slot) =>
        pixels.SafeMemoryMappedViewHandle.DangerousGetHandle() + checked((int)pixels.PointerOffset + bytes * slot);

    private MemoryMappedViewAccessor OpenPixels(Vector2I size)
    {
        if (size == pixelSize && pixelView != null) return pixelView;
        pixelView?.Dispose();
        pixels?.Dispose();
        pixels = MemoryMappedFile.CreateOrOpen($"{key}-pixels-{size.X}x{size.Y}", (long)ByteCount(size) * SlotCount);
        pixelView = pixels.CreateViewAccessor();
        pixelSize = size;
        return pixelView;
    }

    private static bool TryEnter(Mutex mutex, int milliseconds = 0)
    {
        try { return mutex.WaitOne(milliseconds); }
        catch (AbandonedMutexException) { return true; }
    }

    public void Dispose()
    {
        lock (captureLifetime)
        {
            disposed = true;
            pixelView?.Dispose();
            pixels?.Dispose();
            view.Dispose();
            share.Dispose();
            frameLock.Dispose();
            foreach (var slotLock in pixelLocks) slotLock.Dispose();
        }
    }
}
