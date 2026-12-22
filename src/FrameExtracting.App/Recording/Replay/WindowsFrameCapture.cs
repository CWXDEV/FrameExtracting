using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.WinRT;
using Windows.Win32.System.WinRT.Direct3D11;
using Windows.Win32.System.WinRT.Graphics.Capture;
using WinRT;

namespace FrameExtracting.App.Recording.Replay;

// The newest picture of one window or display, from Windows Graphics Capture. Used by one thread.
internal sealed unsafe class WindowsFrameCapture : IDisposable
{
    private const int Buffers = 3;
    private static readonly TimeSpan SettleLimit = TimeSpan.FromMilliseconds(500);
    private readonly WindowsGraphicsDevice _device;
    private readonly HWND _window;
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private Direct3D11CaptureFrame? _frame;
    // A picture that does not fit the window's current size yet, and since when.
    private Direct3D11CaptureFrame? _unsettled;
    private long _unsettledSince;
    private ID3D11Texture2D* _texture;
    private SizeInt32 _size;
    private volatile bool _closed;

    public WindowsFrameCapture(WindowsGraphicsDevice device, nint window, string? display)
    {
        _device = device;
        _window = (HWND)window;
        _item = CreateItem(_window, display);
        _size = _item.Size;
        _item.Closed += (_, _) => _closed = true;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device.WinRt,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, Buffers, _size);
        _session = _pool.CreateCaptureSession(_item);
        HideBorder(_session);
        _session.StartCapture();
    }

    // The window was closed or the display went away.
    public bool IsClosed => _closed;

    // The current picture and the part of it to show. It stays valid until the next Update.
    public ID3D11Texture2D* Texture => _texture;
    public RECT Area { get; private set; }
    public bool FillsDisplay { get; private set; }

    // Returns whether there is a newer picture than at the last call.
    public bool Update()
    {
        // A window that changed size may not draw again, so its last picture gets another look.
        var newest = _unsettled;
        _unsettled = null;
        while (_pool.TryGetNextFrame() is { } next)
        {
            newest?.Dispose();
            newest = next;
        }

        if (newest is null)
        {
            return false;
        }

        var size = newest.ContentSize;
        if (size.Width != _size.Width || size.Height != _size.Height)
        {
            // This frame was cut to the old size. The next one fits.
            _size = size;
            newest.Dispose();
            ReleaseFrame();
            _pool.Recreate(_device.WinRt, DirectXPixelFormat.B8G8R8A8UIntNormalized, Buffers,
                new SizeInt32(Math.Max(1, size.Width), Math.Max(1, size.Height)));
            return false;
        }

        if (GetArea(size) is not { } area)
        {
            _unsettled = newest;
            if (_unsettledSince == 0)
            {
                _unsettledSince = Stopwatch.GetTimestamp();
            }

            return false;
        }

        _unsettledSince = 0;

        ReleaseFrame();
        _frame = newest;
        Area = area;
        using var surface = newest.Surface;
        var access = Com.Query<IDirect3DDxgiInterfaceAccess>((void*)((IWinRTObject)surface).NativeObject.ThisPtr);
        try
        {
            access->GetInterface(out ID3D11Texture2D* texture);
            _texture = texture;
        }
        finally
        {
            Com.Release(ref access);
        }

        return true;
    }

    // The client area of a window in its captured picture, or null while the window is changing size.
    private RECT? GetArea(SizeInt32 size)
    {
        var all = new RECT(0, 0, size.Width, size.Height);
        if (_window.IsNull)
        {
            FillsDisplay = true;
            return all;
        }

        RECT frame;
        if (PInvoke.IsIconic(_window) || PInvoke.DwmGetWindowAttribute(_window,
            DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &frame, (uint)sizeof(RECT)).Failed)
        {
            return null;
        }

        if (GetClientArea(_window) is not { } client)
        {
            return null;
        }

        var monitor = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        FillsDisplay = PInvoke.GetMonitorInfo(PInvoke.MonitorFromWindow(_window,
                MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST), &monitor) &&
            client.left <= monitor.rcMonitor.left && client.top <= monitor.rcMonitor.top &&
            client.right >= monitor.rcMonitor.right && client.bottom >= monitor.rcMonitor.bottom;
        if (frame.Width != size.Width || frame.Height != size.Height)
        {
            // A queued picture can still have the window's previous size. If that lasts, show all of it.
            return _unsettledSince != 0 && Stopwatch.GetElapsedTime(_unsettledSince) > SettleLimit ? all : null;
        }

        var area = new RECT(Math.Max(0, client.left - frame.left), Math.Max(0, client.top - frame.top),
            Math.Min(size.Width, client.right - frame.left), Math.Min(size.Height, client.bottom - frame.top));
        return area.Width >= 2 && area.Height >= 2 ? area : null;
    }

    private static RECT? GetClientArea(HWND window)
    {
        var origin = new System.Drawing.Point();
        return PInvoke.GetClientRect(window, out var client) && PInvoke.ClientToScreen(window, ref origin) &&
            client.right > 0 && client.bottom > 0
            ? new RECT(origin.X, origin.Y, origin.X + client.right, origin.Y + client.bottom) : null;
    }

    public static SizeInt32 GetSize(nint window, string? display)
    {
        if (window != 0)
        {
            return GetClientArea((HWND)window) is { } client ? new SizeInt32(client.Width, client.Height)
                : throw new InvalidOperationException("Could not determine the capture source resolution.");
        }

        return CreateItem(default, display).Size;
    }

    private static GraphicsCaptureItem CreateItem(HWND window, string? display)
    {
        const string name = "Windows.Graphics.Capture.GraphicsCaptureItem";
        HSTRING text = default;
        IGraphicsCaptureItemInterop* interop = null;
        void* item = null;
        // GraphicsCaptureItem's default interface
        var itemId = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        try
        {
            fixed (char* characters = name)
            {
                PInvoke.WindowsCreateString(characters, (uint)name.Length, &text).ThrowOnFailure();
            }

            var interopId = typeof(IGraphicsCaptureItemInterop).GUID;
            PInvoke.RoGetActivationFactory(text, &interopId, (void**)&interop).ThrowOnFailure();
            if (window.IsNull)
            {
                interop->CreateForMonitor(FindDisplay(display), &itemId, &item);
            }
            else
            {
                interop->CreateForWindow(window, &itemId, &item);
            }

            return GraphicsCaptureItem.FromAbi((nint)item);
        }
        finally
        {
            if (item is not null)
            {
                Marshal.Release((nint)item);
            }

            Com.Release(ref interop);
            PInvoke.WindowsDeleteString(text);
        }
    }

    [ThreadStatic] private static string? _wantedDisplay;
    [ThreadStatic] private static HMONITOR _foundDisplay;

    private static HMONITOR FindDisplay(string? name)
    {
        _wantedDisplay = name;
        _foundDisplay = default;
        PInvoke.EnumDisplayMonitors(default, null, &CheckDisplay, default);
        return !_foundDisplay.IsNull ? _foundDisplay
            : throw new InvalidOperationException("The selected display is not connected.");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static BOOL CheckDisplay(HMONITOR monitor, HDC context, RECT* area, LPARAM parameter)
    {
        var info = new MONITORINFOEXW();
        info.monitorInfo.cbSize = (uint)sizeof(MONITORINFOEXW);
        if (PInvoke.GetMonitorInfo(monitor, (MONITORINFO*)&info) &&
            info.szDevice.ToString().Equals(_wantedDisplay, StringComparison.OrdinalIgnoreCase))
        {
            _foundDisplay = monitor;
            return false;
        }

        return true;
    }

    // Windows 11 can capture without its yellow border. The property is newer than the SDK this app targets.
    private static void HideBorder(GraphicsCaptureSession session)
    {
        var id = new Guid("F2CDD966-22AE-5EA1-9596-3A289344C3BE"); // IGraphicsCaptureSession3
        var unknown = ((IWinRTObject)session).NativeObject.ThisPtr;
        if (Marshal.QueryInterface(unknown, in id, out var session3) >= 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, byte, int>)(*(void***)session3)[7])(session3, 0);
            Marshal.Release(session3);
        }
    }

    private void ReleaseFrame()
    {
        Com.Release(ref _texture);
        _frame?.Dispose();
        _frame = null;
    }

    public void Dispose()
    {
        ReleaseFrame();
        _unsettled?.Dispose();
        _session.Dispose();
        _pool.Dispose();
    }
}
