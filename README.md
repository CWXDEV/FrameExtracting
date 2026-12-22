# FrameExtracting

FrameExtracting is a native desktop screen recorder in development using C#, .NET 11, and Avalonia XAML. The Windows 11 x64 prototype records a selected display or window and saves instant replays as MP4 at up to 60 fps. It captures desktop audio by default and supports an optional microphone. The Linux x64 desktop preview opens the app without capture or instant replay. macOS support is planned.

## Downloads and releases

Download and extract the portable archive from [GitHub Releases](https://github.com/CWXDEV/FrameExtracting/releases). The Windows ZIP runs on Windows 11 x64 and requires the x64 Visual C++ Redistributable. The Linux tarball runs on x64 Linux with X11 or XWayland. On Ubuntu, the desktop preview uses `libx11-6`, `libice6`, `libsm6`, and `libfontconfig1`. Launch `FrameExtracting.exe` on Windows or `./FrameExtracting` on Linux from the extracted folder.

Push an annotated version tag such as `v0.1.0` to publish a release. The Desktop release workflow combines the tag message with commit history and GitHub-generated notes. It verifies both archives and their SHA-256 checksums before publishing. Tags such as `v0.1.0-rc.1` publish as prereleases. A manual [GitHub Actions](https://github.com/CWXDEV/FrameExtracting/actions/workflows/release.yml) run on a branch builds test archives. Run `gh workflow run release.yml --ref v0.1.0` to run the publishing workflow again for an existing tag.

## Software updates

Open **Software updates** and select **Check for updates**. Enable **Check for updates on startup** to check in the background whenever FrameExtracting opens. The checker looks for stable GitHub releases and lets you open the release notes before installing.

In an extracted Windows or Linux portable release, **Update and restart** verifies the download and replaces the packaged files in the same folder. Keep that folder writable and close any other copies running from it. Your settings and recordings stay in their existing locations. Finish active recordings and replay saves before updating. Restarting clears the replay buffer and re-enables replay if it was enabled. Source builds can download the release from the same panel.

## Build and run

Install the .NET 11 SDK. From the repository root:

```sh
dotnet build -c Release
dotnet run --project src/FrameExtracting.App -c Release
```

On Windows 11 x64, select a capture source and an output folder, then use **Start recording** and **Stop recording**. The Windows backend requires the x64 Visual C++ Redistributable. It uses the bundled [ScreenRecorderLib](vendor/ScreenRecorderLib) for Windows Graphics Capture, Direct3D 11, Media Foundation, and WASAPI. H.264 and HEVC prefer hardware encoding and can fall back to software. AV1 requires hardware encoding. Gameplay benchmarks are pending.

## Capture settings

- **Source resolution** uses the display or window's pixel dimensions at the start of capture. AV1 can round the width down by up to seven pixels to keep the encoder's padding out of the video. **1080p** records at 1920×1080.
- Window capture uses the client area, excluding the Windows title bar and frame.
- **Follow active window** is the default capture source. It switches to the full primary display when no recordable window has focus and follows the next recordable window. Using FrameExtracting's controls keeps the current capture target. Pick a named window to keep capturing that window. In follow mode, **Source resolution** sets the frame size from the initial target. Later targets fill the frame with a centered crop when their aspect ratio differs.
- Choose **H.264**, **HEVC (H.265)**, or **AV1** under **Video codec** before starting a manual recording or enabling replay. Both use this setting. AV1 appears on Windows 11 25H2 or later when the driver exposes a Media Foundation hardware AV1 encoder.
- **Video bitrate** sets the encoder target from 1 to 200 Mb/s for recordings and replays. The default is 12 Mb/s.
- Capture settings and folder choices are restored on launch. If the saved source is unavailable, the app selects the first available source.
- **Show on-screen indicator** displays capture status in the top-right of the primary display. Windows excludes the indicator from captured footage.
- FrameExtracting requests capture without the Windows border. If the border still appears, open **Windows border settings** and allow desktop apps to turn off the screenshot border. Windows applies the current permission and policy.

## Windows system tray

FrameExtracting appears in the notification area when the app starts. Click the icon to reopen the window, or right-click for recording, replay, and **Quit**. Closing the window sends the app to the tray and keeps any active capture running. Use **Quit** to stop capture and exit.

If Windows places the icon in the hidden icons menu, drag it into the visible notification area.

Select **Add to Start menu** in **Capture settings** to list FrameExtracting under **All apps** for your Windows account. Select it again from the new location if you move the portable folder.

FrameExtracting runs one instance per user. Opening it again brings the existing window forward, including when it is in the tray.

Enable **Start with Windows** to launch FrameExtracting in the tray after signing in. If instant replay was enabled, it starts a fresh buffer and uses **Follow active window** if the saved source is unavailable.

Enable **Start with administrator mode** to request administrator access when FrameExtracting launches, including at sign-in. Approve the Windows prompt if you need shortcuts to work in a game that also runs as administrator. If you decline, FrameExtracting opens in standard mode.

## Keyboard shortcuts

| Default | Action |
| --- | --- |
| Ctrl+Shift+F9 | Start or stop recording |
| Ctrl+Shift+F10 | Save the current replay when footage is available |

The shortcuts work while FrameExtracting is hidden in the Windows tray. In **Keyboard shortcuts**, click a shortcut, then press and release a single key or hold several keys together and release them. Select **Clear** to disable it. Changes take effect immediately and are saved for the next launch.

Shortcuts fire when you release a key in the combination, even if you were already holding another key, such as a movement key. Hold only the Ctrl, Alt, Shift, and Windows modifiers in the shortcut. Windows and the foreground app can also respond to those keys. Firmware-only keys and secure Windows shortcuts may be unavailable.

## Instant replay

1. Select a capture source, video codec, frame rate, and audio options.
2. Set the replay duration, up to 1,200 seconds (20 minutes). Choose **RAM** or **Disk**. In Capture settings, **Replay cache folder (Disk mode)** stores temporary replay data and **Output folder** stores finished videos.
3. Select **Enable replay**. **Save replay** writes the last N seconds up to that moment without re-encoding. Replay automatically re-enables on the next launch if it was enabled when the app closed.

For **Follow active window**, turn on **Separate replay by window** to save each window visit as its own clip. The replay duration applies across all windows together. One save exports each visit in that range as its own MP4. Brief focus changes are ignored.

Replay keeps one video size while it follows windows: the main display's resolution with **Use source resolution**, otherwise 1920x1080. Smaller windows are centered with black bars. If the encoder fails, it restarts by itself and the clip holds the last picture for that moment.

With **Separate replay by window**, each save creates one folder under **Output folder**, such as `replays - 2026-12-04 18-10-59.315`. Clips are numbered from 1 in playback order and use `number-program-length.mp4`, such as `1-explorer-00h00m04s.mp4` and `2-aion-00h00m22s.mp4`.

Manual recordings and standard replay saves go in a subfolder named after the captured program's executable. For **Follow active window**, a recording uses the program captured when it starts, and a replay uses the program shown for most of the clip. Display captures and sources without an identifiable program use `unknown`.

FrameExtracting shows its own notification in a corner of the screen after saving a recording or replay, with the saved file path, an **Open folder** button, and a short chime. The card stays out of your recordings and never takes focus from a game. The **Notifications** section turns the card and the sound off separately, picks which corner of the screen the card appears in, and has a **Test notification** button.

Manual recordings and standard replay saves use `program - yyyy-MM-dd - HH-mm-ss.fff - 00h00m00s.mp4`. The local timestamp marks recording start or when **Save replay** was pressed. In all filenames, length is the saved video's duration rounded to the nearest second.

Replay defaults to 30 seconds. A clip has exactly the chosen length, or less when the buffer has not filled yet. Only one save runs at a time: pressing save again before it is done shows a notification instead. A successful save empties the buffer, so the next clip starts where the last one ended. A failed save keeps the footage. Locking Windows, sleep, sign-out, and switching users also empty the buffer, and replay starts over when you are back at the desktop. Starting a manual recording clears and pauses any armed replay. After the recording finishes, replay re-arms with an empty buffer if it was armed before.

## First release scope

- Start and stop recording from a button, tray menu, or global shortcut. Save H.264, HEVC, or hardware AV1 MP4 from a display, selected window, or active window, with desktop audio and an optional microphone.
- Save the last N seconds while replay is armed. Default to 30 seconds and show the amount available as the buffer fills.
- Choose RAM or disk for the encoded replay buffer. Choose the cache folder in disk mode and the finished clips folder independently.
- Use hardware encoding and run a single capture session at a time. Bound frame queues and drop capture frames under load to preserve gameplay responsiveness. Leave display refresh rate and game FPS settings alone.
- Measure game FPS and frame times against baseline runs before release. Test recording, both replay storage modes, and the handoff between them. Aim for no measurable gameplay slowdown on the supported test rigs.

## Implementation order

1. Prove Windows Graphics Capture, D3D11, Media Foundation hardware encoding, and WASAPI with a playable 1080p60 clip. Measure CPU, RAM, VRAM, and game frame times on AMD, NVIDIA, and Intel.
2. Implement the shared recording and replay engine, bounded storage, and MP4 export. Wire the desktop controls and shortcuts to the same commands.
3. Qualify the Windows release and add Linux Wayland capture through PipeWire and macOS capture through ScreenCaptureKit and VideoToolbox.
