using System;
using System.Runtime.CompilerServices;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.System.Com;
using WinRT;

namespace FrameExtracting.App.Recording.Replay;

internal static unsafe class Com
{
    public static void Release<T>(ref T* pointer) where T : unmanaged
    {
        if (pointer is not null)
        {
            ((IUnknown*)pointer)->Release();
            pointer = null;
        }
    }

    public static T* Query<T>(void* pointer) where T : unmanaged
    {
        ((IUnknown*)pointer)->QueryInterface(out T* result).ThrowOnFailure();
        return result;
    }

}

// The Direct3D device that capture, scaling and encoding share, so frames never leave the graphics card.
internal sealed unsafe class WindowsGraphicsDevice : IDisposable
{
    public ID3D11Device* Device;
    public ID3D11DeviceContext* Context;
    public ID3D11VideoDevice* VideoDevice;
    public ID3D11VideoContext1* VideoContext;
    public IDirect3DDevice WinRt { get; }

    public WindowsGraphicsDevice()
    {
        try
        {
            fixed (ID3D11Device** device = &Device)
            fixed (ID3D11DeviceContext** context = &Context)
            {
                PInvoke.D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE, default,
                    D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT |
                    D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
                    null, 0, PInvoke.D3D11_SDK_VERSION, device, null, context).ThrowOnFailure();
            }

            var multithread = Com.Query<ID3D11Multithread>(Context);
            multithread->SetMultithreadProtected(true);
            Com.Release(ref multithread);
            VideoDevice = Com.Query<ID3D11VideoDevice>(Device);
            VideoContext = Com.Query<ID3D11VideoContext1>(Context);

            var dxgi = Com.Query<IDXGIDevice>(Device);
            Windows.Win32.System.WinRT.IInspectable* inspectable = null;
            try
            {
                PInvoke.CreateDirect3D11DeviceFromDXGIDevice(dxgi, &inspectable).ThrowOnFailure();
                WinRt = MarshalInterface<IDirect3DDevice>.FromAbi((nint)inspectable);
            }
            finally
            {
                Com.Release(ref inspectable);
                Com.Release(ref dxgi);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool IsLost => Device->GetDeviceRemovedReason().Failed;

    public LUID AdapterId
    {
        get
        {
            var dxgi = Com.Query<IDXGIDevice>(Device);
            IDXGIAdapter* adapter = null;
            try
            {
                dxgi->GetAdapter(&adapter);
                return adapter->GetDesc().AdapterLuid;
            }
            finally
            {
                Com.Release(ref adapter);
                Com.Release(ref dxgi);
            }
        }
    }

    public void Dispose()
    {
        WinRt?.Dispose();
        Com.Release(ref VideoContext);
        Com.Release(ref VideoDevice);
        Com.Release(ref Context);
        Com.Release(ref Device);
    }
}
