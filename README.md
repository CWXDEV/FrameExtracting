# FrameExtracting

FrameExtracting is a native desktop screen recorder in development using C#, .NET 11, and Avalonia XAML. The initial scaffold opens a desktop window. Capture work starts on Windows 11, with Linux and macOS planned behind platform-specific adapters.

## Build and run

Install the .NET 11 SDK. From the repository root:

```sh
dotnet build -c Release
dotnet run --project src/FrameExtracting.App -c Release
```

## First release scope

- Start and stop recording from a button, tray menu, or global shortcut. Save H.264/AAC MP4 from a display or window, with desktop audio and an optional microphone.
- Save the last N seconds with a separate action, including while recording. Default to 30 seconds and show the amount available as the buffer fills.
- Choose RAM or disk for the encoded replay buffer. Set a storage cap, choose the cache folder in disk mode, and choose the finished clips folder independently.
- Use hardware encoding and share the encoded stream between recording and replay. Bound frame queues and drop capture frames under load to preserve gameplay responsiveness. Leave display refresh rate and game FPS settings alone.
- Measure game FPS and frame times against baseline runs before release. Test recording, both replay storage modes, and replay export during recording. Aim for no measurable gameplay slowdown on the supported test rigs.

## Implementation order

1. Prove Windows Graphics Capture, D3D11, Media Foundation hardware encoding, and WASAPI with a playable 1080p60 clip. Measure CPU, RAM, VRAM, and game frame times on AMD, NVIDIA, and Intel.
2. Implement the shared recording and replay engine, bounded storage, and MP4 export. Wire the desktop controls and shortcuts to the same commands.
3. Qualify the Windows release and add Linux Wayland capture through PipeWire and macOS capture through ScreenCaptureKit and VideoToolbox.
