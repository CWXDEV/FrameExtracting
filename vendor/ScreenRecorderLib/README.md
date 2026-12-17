# ScreenRecorderLib for Windows x64

FrameExtracting bundles [ScreenRecorderLib 7.0.1](https://github.com/sskodje/ScreenRecorderLib/tree/646383234187efd3854e6b1069612b80c3ab9981) with [a patch](recording.patch) that adds Media Foundation AV1 hardware encoding, HEVC replay capture, an option to write microphone audio to its own track, and audio capture fixes: late audio is dropped instead of delaying a source for the rest of the recording, short device stalls no longer count as silence, the capture follows default device changes and reopens a device that was invalidated, and silent packets are zeroed. The application builds with the .NET SDK alone.

To rebuild the DLL, install Visual Studio 2026 Build Tools with MSVC x64, ATL, C++/CLI, Windows SDK 10.0.26100.0, and the .NET Framework 4.8 SDK and targeting pack. Run from the repository root using PowerShell 7.

```powershell
pwsh -File vendor/ScreenRecorderLib/Build.ps1
```

The script checks out the pinned upstream source under the ignored `obj` directory, applies the patch, and replaces the bundled DLL after a successful build.
