using System;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi.Common;

namespace FrameExtracting.App.Recording.Replay;

// Draws a captured picture onto the encoder's fixed canvas, in the colors video uses.
internal sealed unsafe class WindowsFrameScaler(WindowsGraphicsDevice device, int width, int height) : IDisposable
{
    private ID3D11VideoProcessorEnumerator* _enumerator;
    private ID3D11VideoProcessor* _processor;
    private (int Width, int Height) _input;

    public void Draw(ID3D11Texture2D* source, RECT area, bool enlarge, ID3D11Texture2D* canvas)
    {
        D3D11_TEXTURE2D_DESC description;
        source->GetDesc(&description);
        Prepare((int)description.Width, (int)description.Height);

        ID3D11VideoProcessorInputView* input = null;
        ID3D11VideoProcessorOutputView* output = null;
        try
        {
            var inputDescription = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
            {
                ViewDimension = D3D11_VPIV_DIMENSION.D3D11_VPIV_DIMENSION_TEXTURE2D
            };
            device.VideoDevice->CreateVideoProcessorInputView((ID3D11Resource*)source, _enumerator, &inputDescription, &input);
            var outputDescription = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC
            {
                ViewDimension = D3D11_VPOV_DIMENSION.D3D11_VPOV_DIMENSION_TEXTURE2D
            };
            device.VideoDevice->CreateVideoProcessorOutputView((ID3D11Resource*)canvas, _enumerator, &outputDescription, &output);

            var target = Fit(area.Width, area.Height, enlarge);
            var context = device.VideoContext;
            context->VideoProcessorSetStreamSourceRect(_processor, 0, true, &area);
            context->VideoProcessorSetStreamDestRect(_processor, 0, true, &target);
            var stream = new D3D11_VIDEO_PROCESSOR_STREAM { Enable = true, pInputSurface = input };
            context->VideoProcessorBlt(_processor, output, 0, 1, &stream);
        }
        finally
        {
            Com.Release(ref input);
            Com.Release(ref output);
        }
    }

    // Centered with black bars. Small windows keep their size, so their text stays sharp.
    private RECT Fit(int sourceWidth, int sourceHeight, bool enlarge)
    {
        var scale = Math.Min((double)width / sourceWidth, (double)height / sourceHeight);
        if (!enlarge)
        {
            scale = Math.Min(1, scale);
        }

        // Cutting a pixel or two off an odd size is better than blurring the whole picture.
        var fittedWidth = Math.Min(width, Math.Max(2, (int)Math.Round(sourceWidth * scale)));
        var fittedHeight = Math.Min(height, Math.Max(2, (int)Math.Round(sourceHeight * scale)));
        var left = (width - fittedWidth) / 2 & ~1;
        var top = (height - fittedHeight) / 2 & ~1;
        return new RECT(left, top, left + fittedWidth, top + fittedHeight);
    }

    private void Prepare(int inputWidth, int inputHeight)
    {
        if (_processor is not null && _input == (inputWidth, inputHeight))
        {
            return;
        }

        Dispose();
        var content = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
        {
            InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
            InputFrameRate = new DXGI_RATIONAL { Numerator = 60, Denominator = 1 },
            OutputFrameRate = new DXGI_RATIONAL { Numerator = 60, Denominator = 1 },
            InputWidth = (uint)inputWidth,
            InputHeight = (uint)inputHeight,
            OutputWidth = (uint)width,
            OutputHeight = (uint)height,
            Usage = D3D11_VIDEO_USAGE.D3D11_VIDEO_USAGE_PLAYBACK_NORMAL
        };
        fixed (ID3D11VideoProcessorEnumerator** enumerator = &_enumerator)
        fixed (ID3D11VideoProcessor** processor = &_processor)
        {
            device.VideoDevice->CreateVideoProcessorEnumerator(&content, enumerator);
            device.VideoDevice->CreateVideoProcessor(_enumerator, 0, processor);
        }

        _input = (inputWidth, inputHeight);
        var context = device.VideoContext;
        context->VideoProcessorSetStreamFrameFormat(_processor, 0, D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        // Otherwise drivers may "enhance" the picture.
        context->VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
        context->VideoProcessorSetStreamColorSpace1(_processor, 0, DXGI_COLOR_SPACE_TYPE.DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
        context->VideoProcessorSetOutputColorSpace1(_processor, DXGI_COLOR_SPACE_TYPE.DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709);
        var black = new D3D11_VIDEO_COLOR();
        black.RGBA.A = 1;
        context->VideoProcessorSetOutputBackgroundColor(_processor, false, &black);
        var all = new RECT(0, 0, width, height);
        context->VideoProcessorSetOutputTargetRect(_processor, true, &all);
    }

    public void Dispose()
    {
        Com.Release(ref _processor);
        Com.Release(ref _enumerator);
    }
}
