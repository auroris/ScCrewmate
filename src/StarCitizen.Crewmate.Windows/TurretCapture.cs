using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using StarCitizen.Crewmate.Core;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace StarCitizen.Crewmate.Windows;

/// <summary>Reads fresh Windows Graphics Capture frames of the focused game client at 1080p HUD scale.</summary>
public sealed class TurretCapture(
    WindowMatcher gameWindow,
    TargetMarkerColor? selectedColor = null,
    INeuralHudDetector? neuralDetector = null,
    HudDetectionMode detectionMode = HudDetectionMode.Hybrid) : IDisposable
{
    private const int Height = 1080;
    private const int MaxFrameAgeMilliseconds = 150;
    private const DirectXPixelFormat Format = DirectXPixelFormat.B8G8R8A8UIntNormalized;
    private readonly object _arrival = new();
    private readonly TurretHud _hud = new(selectedColor, neuralDetector, detectionMode);
    private IDirect3DDevice? _device;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private SizeInt32 _size;
    private nint _window;
    private bool _frameReady;
    private long _lastFrame;
    private int _width;
    private int[] _pixels = [];

    /// <summary>Raised on the reading thread when the YOLO detector throws and the HUD reader falls back to rules.</summary>
    public event Action<Exception>? NeuralDetectorFailed
    {
        add => _hud.NeuralDetectorFailed += value;
        remove => _hud.NeuralDetectorFailed -= value;
    }

    /// <summary>True while a YOLO failure has the HUD reader on rules alone.</summary>
    public bool NeuralDisabled => _hud.NeuralDisabled;

    public TurretSight Read()
    {
        var window = ForegroundWindow.FindWindow(gameWindow, _window, excludeMinimized: true);
        if (window == 0)
        {
            Stop();
            return default;
        }
        long capturedAt;
        try
        {
            if (_window != window)
            {
                Stop();
                if (!GraphicsCaptureSession.IsSupported()) return default;
                var item = WindowCaptureInterop.ForWindow(window);
                _size = item.Size;
                if (_size.Width <= 0 || _size.Height <= 0) return default;
                _device = WindowCaptureInterop.CreateDevice();
                _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_device, Format, 2, _size);
                _pool.FrameArrived += FrameArrived;
                _session = _pool.CreateCaptureSession(item);
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) _session.IsCursorCaptureEnabled = false;
                _session.StartCapture();
                _window = window;
            }

            var frame = NextFrame();
            if (frame is null) return default;
            var size = frame.ContentSize;
            if (size.Width != _size.Width || size.Height != _size.Height)
            {
                frame.Dispose();
                if (size.Width <= 0 || size.Height <= 0) return default;
                _pool!.Recreate(_device!, Format, 2, size);
                _size = size;
                return default;
            }

            using var frameLifetime = frame;
            // SystemRelativeTime is the compositor's QPC timestamp, including time spent in the frame pool.
            capturedAt = (long)((Int128)frame.SystemRelativeTime.Ticks * Stopwatch.Frequency / TimeSpan.TicksPerSecond);
            if (capturedAt <= _lastFrame || Stopwatch.GetElapsedTime(capturedAt).TotalMilliseconds > MaxFrameAgeMilliseconds) return default;
            _lastFrame = capturedAt;
            var client = ClientArea(window, size);
            if (client.IsEmpty || client.Width * (double)Height / client.Height < TurretHud.Size) return default;
            using var bitmap = SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask().GetAwaiter().GetResult();
            if (!CopyClient(bitmap, client)) return default;
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // A closed window, a revoked capture or a lost graphics device supplies no HUD observation.
            Stop();
            return default;
        }
        if (!ForegroundWindow.MatchesWindow(window, gameWindow, excludeMinimized: true)) return default;
        var sight = _hud.Read(_pixels, _width, Height, capturedAt);
        return ForegroundWindow.MatchesWindow(window, gameWindow, excludeMinimized: true) &&
            Stopwatch.GetElapsedTime(capturedAt).TotalMilliseconds <= MaxFrameAgeMilliseconds
            ? sight with { CapturedAt = capturedAt } : default;
    }

    private void FrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_arrival)
        {
            _frameReady = true;
            Monitor.Pulse(_arrival);
        }
    }

    private Direct3D11CaptureFrame? NextFrame()
    {
        lock (_arrival)
        {
            if (!_frameReady) Monitor.Wait(_arrival, 50);
            _frameReady = false;
        }
        Direct3D11CaptureFrame? latest = null;
        while (_pool!.TryGetNextFrame() is { } next)
        {
            latest?.Dispose();
            latest = next;
        }
        return latest;
    }

    private static Int32Rect ClientArea(nint window, SizeInt32 size)
    {
        var oldDpi = SetThreadDpiAwarenessContext(-4);
        try
        {
            if (!GetClientRect(window, out var rect) || rect.Right <= 0 || rect.Bottom <= 0) return Int32Rect.Empty;
            if (rect.Right == size.Width && rect.Bottom == size.Height) return new(0, 0, size.Width, size.Height);
            const int extendedFrameBounds = 9;
            var origin = new Point();
            if (DwmGetWindowAttribute(window, extendedFrameBounds, out var bounds, Marshal.SizeOf<Rect>()) < 0 ||
                !ClientToScreen(window, ref origin)) return Int32Rect.Empty;
            int left = Math.Max(0, origin.X - bounds.Left), top = Math.Max(0, origin.Y - bounds.Top);
            if (left + rect.Right > size.Width || top + rect.Bottom > size.Height) return Int32Rect.Empty;
            return new(left, top, rect.Right, rect.Bottom);
        }
        finally { if (oldDpi != 0) SetThreadDpiAwarenessContext(oldDpi); }
    }

    private bool CopyClient(SoftwareBitmap bitmap, Int32Rect client)
    {
        using var buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Read);
        using var reference = buffer.CreateReference();
        reference.As<WindowCaptureInterop.IMemoryBufferByteAccess>().GetBuffer(out var address, out var capacity);
        var plane = buffer.GetPlaneDescription(0);
        int offset = checked(plane.StartIndex + client.Y * plane.Stride + client.X * 4);
        int length = checked((client.Height - 1) * plane.Stride + client.Width * 4);
        if (offset < 0 || (long)offset + length > capacity) return false;
        address += offset;
        _width = (int)Math.Round(client.Width * (double)Height / client.Height);
        if (_pixels.Length != _width * Height) _pixels = new int[_width * Height];
        if (client.Height == Height)
        {
            if (plane.Stride == _width * 4) Marshal.Copy(address, _pixels, 0, _pixels.Length);
            else for (int y = 0; y < Height; y++) Marshal.Copy(address + y * plane.Stride, _pixels, y * _width, _width);
        }
        else
        {
            var source = BitmapSource.Create(client.Width, client.Height, 96, 96, PixelFormats.Bgr32, null, address, length, plane.Stride);
            var scaled = new TransformedBitmap(source, new ScaleTransform(_width / (double)client.Width, Height / (double)client.Height));
            scaled.CopyPixels(_pixels, _width * 4, 0);
        }
        return true;
    }

    /// <summary>Transfers the last captured pixels and reuses a spare buffer for the next capture.</summary>
    public (int Width, int[] Pixels) TakeFrame(int[]? spare = null)
    {
        var pixels = _pixels;
        _pixels = spare?.Length == pixels.Length ? spare : new int[pixels.Length];
        return (_width, pixels);
    }

    public void Stop()
    {
        if (_pool is not null) _pool.FrameArrived -= FrameArrived;
        _session?.Dispose();
        _pool?.Dispose();
        _device?.Dispose();
        _session = null;
        _pool = null;
        _device = null;
        _window = 0;
        _lastFrame = 0;
        lock (_arrival) _frameReady = false;
        // A new window or a capture restart must not continue the previous target, sight or marker color.
        _hud.Reset();
    }

    public void Dispose() => Stop();

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint value);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out Rect value, int bytes);
}
