# FlowCut

**A free, open-source video editor for Windows 11 — simple like CapCut, precise like a pro tool.** Built with C#/.NET 8, WinUI 3 and FFmpeg.

<!-- Add a screenshot here: drop an image in docs/ and reference it, e.g. ![FlowCut](docs/screenshot.png) -->

## Download

Get the latest build from the [**Releases**](https://github.com/omarazeem482-coder/flowcut/releases) page:

- **Most PCs (Intel/AMD):** `FlowCut-Setup-x64.exe`
- **ARM PCs (Snapdragon, Surface Pro X):** `FlowCut-Setup-ARM64.exe`
- **Portable (no install):** `FlowCut-x64.zip` — extract and run `FlowCut.exe`

> **Note on the Windows warning:** FlowCut isn't code-signed yet, so Windows may show an "unknown publisher" warning or block it via Smart App Control. The project is applying to the [SignPath Foundation](https://signpath.org/) free signing program to fix this — see [Code signing](#code-signing) below.

## Features

- **Editing:** multi-track timeline, blade/slip/slide/roll tools, ripple edits, snapping, magnetic main track, transitions
- **Motion graphics:** keyframes with a graph editor, text and shapes, 50+ effects, colour correction, pen masks, track mattes, speed ramps
- **After Effects–style:** nulls and parenting, precomps, expressions, 3D layers with a camera, corner pin, planar tracking, custom shaders
- **AI tools (on-device):** background removal, auto captions, voice cleanup, voice changer, smooth skin, silence and filler-word removal
- **Text:** 1,900+ fonts, per-letter animators, curved text, letter spacing, text-to-speech
- **Get tab:** link downloader (for content you own or have rights to), beat cuts, auto-ducking, voice-over, auto reframe for vertical video
- **Export:** presets for YouTube, TikTok/Reels/Shorts, Instagram and ProRes, with hardware encoding (NVENC, AMF, Quick Sync)
- **Performance:** GPU-accelerated preview, RAM preview, automatic proxies for heavy footage

See [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) for the design, and the phase reports [`PHASE1`](docs/PHASE1.md), [`PHASE2`](docs/PHASE2.md), [`PHASE3`](docs/PHASE3.md), [`PHASE4`](docs/PHASE4.md) for what works and the known limitations.

## Requirements

- Windows 11 (or Windows 10 version 2004 / build 19041 or later), x64 or ARM64
- [Visual Studio 2022](https://visualstudio.microsoft.com/) 17.8 or later, with these workloads:
  - **.NET desktop development**
  - **Windows application development**, with the *Windows App SDK C# Templates* component
- .NET 8 SDK (installed with Visual Studio)
- FFmpeg (see step 1 below)

## Get FlowCut.exe (easiest)

Double-click **`Build-FlowCut.cmd`**. It installs the .NET 8 SDK if needed, downloads FFmpeg and builds the app, which takes a few minutes the first time. When it's done you get:

- `dist\FlowCut-x64\FlowCut.exe`, which also gets a shortcut on your Desktop
- `dist\FlowCut-x64.zip`, a portable copy that runs on any Windows 10/11 PC with nothing else to install

You can also build in the cloud: push this folder to a GitHub repository and the included workflow (`.github/workflows/build.yml`) builds `FlowCut-x64.zip` and `FlowCut-ARM64.zip` on GitHub's Windows machines. Find them under **Actions → Build FlowCut → Artifacts**.

## Build and run (developers)

1. **Get FFmpeg** (one time). From the repository folder, in PowerShell:
   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\get-ffmpeg.ps1
   ```
   This puts `ffmpeg.exe` and `ffprobe.exe` in `src\FlowCut.App\ffmpeg\`, and they are copied next to `FlowCut.exe` on build. FlowCut also finds FFmpeg on your `PATH`, or in a folder you choose the first time it starts.
2. Open **`FlowCut.sln`** in Visual Studio.
3. Pick the **x64** platform (or **ARM64**), set **FlowCut.App** as the startup project and press **F5**.

From the command line:

```powershell
dotnet build src\FlowCut.App -c Release -p:Platform=x64
$env:FLOWCUT_FFMPEG_DIR = "$PWD\src\FlowCut.App\ffmpeg"   # lets the FFmpeg integration tests run
dotnet test
dotnet publish src\FlowCut.App -c Release -p:Platform=x64 -o publish\x64   # self-contained folder
```

On the first build, NuGet downloads the Windows App SDK, Win2D and NAudio. If NuGet reports that a version can't be found, update that package to its latest stable version in *Manage NuGet Packages*. Phase 1 uses no preview APIs.

## Using FlowCut

- **Import:** drag files onto the window, or press **Import**. When the timeline is empty, the first files go straight onto it, and the canvas matches the first video's shape and frame rate.
- **Add to the timeline:** double-click a file, or drag it onto a track.
- **Cut:** move the playhead and press **Ctrl+K** (or **S**), or pick the blade tool (**C**) and click a clip.
- **Trim:** drag a clip's edge. Hold **Shift** while dragging the right edge to ripple the later clips.
- **Transitions:** right-click a clip, then choose **Add transition in**. Adjust its length, easing and direction in the Inspector.
- **Pro mode** (toggle at the top right): slip (**Y**), slide (**U**) and roll (**N**) tools, track locks and the History panel. **Alt**+drag a cut also rolls it.
- **Animate:** select a clip, click the stopwatch next to any property in the Inspector, move the playhead and change the value. The graph button opens the curve editor.
- **Text, effects, transitions, elements:** tabs on the left. Click to add at the playhead (effects go on the selected clip).
- **Get tab:** download from a link (only content you own or have permission to use), auto captions, remove silences or "um"s, cut to the beat, auto-duck music, record a voice-over, track motion, auto reframe for vertical video.
- **Export:** **Ctrl+E**. Presets cover YouTube, TikTok/Reels/Shorts, Instagram and ProRes. FlowCut uses NVENC, AMF or Quick Sync automatically when your GPU supports them.

| Keys | Action | Keys | Action |
|---|---|---|---|
| Space | Play / pause | J / K / L | Shuttle reverse / stop / forward (press again for 2×, 4×, 8×) |
| ← / → | Previous / next frame | Shift+← / → | Back / forward one second |
| V / C | Select / blade tool | Y / U / N | Slip / slide / roll (Pro) |
| Ctrl+K, S | Split at playhead | Del / Shift+Del | Delete / ripple delete |
| Ctrl+Z / Ctrl+Y | Undo / redo | Ctrl+T | Add cross dissolve |
| Ctrl+S / Ctrl+O / Ctrl+N | Save / open / new | Ctrl+I / Ctrl+E | Import / export |
| Shift+S | Snapping on/off | Shift+Z | Zoom timeline to fit |
| M / Shift+M / Ctrl+M | Add marker / next / previous | Ctrl+Enter | RAM preview |

To change shortcuts, use **View → Edit keyboard shortcuts**, which opens `%LOCALAPPDATA%\FlowCut\shortcuts.json`, then restart FlowCut.

## Repository layout

```
src/FlowCut.Core     engine: time, model, editing, undo, rendering, audio mix, export, persistence
src/FlowCut.Media    FFmpeg backends: probe, decode, encode, hardware detection, proxies
src/FlowCut.App      WinUI 3 app
tests/               xUnit tests (Core: pure engine; Media: real FFmpeg integration)
docs/                architecture and phase reports
scripts/             get-ffmpeg.ps1
```

## Your data

- **Autosave:** every 60 s to `%LOCALAPPDATA%\FlowCut\Autosave`. After a crash, FlowCut offers to recover on the next start.
- **Proxies** for heavy footage (6K+, 10-bit HEVC 4K): `%LOCALAPPDATA%\FlowCut\Proxies`.
- **Log:** `%LOCALAPPDATA%\FlowCut\flowcut.log`. Open it with **Help → Open log folder**.

## License

FlowCut is open source under the [MIT License](LICENSE).

## Code signing

Official Windows release downloads are built automatically by GitHub Actions
from this public repository. FlowCut is applying to the
[SignPath Foundation](https://signpath.org/) free code signing program for
open-source software; see the [code signing policy](CODE_SIGNING_POLICY.md).
Until signing is in place, Windows may warn that the publisher is unverified.
