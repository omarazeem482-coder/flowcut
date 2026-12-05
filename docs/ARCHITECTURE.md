# FlowCut — Architecture Overview

FlowCut is a native Windows 11 video editor. It aims to be as simple as CapCut in **Simple mode**, and to offer After Effects-style motion graphics in **Pro mode**. This document describes the whole system and how it is built in three phases. Each phase ships as a working app.

---

## 1. Design principles

1. **The engine knows nothing about the UI.** `FlowCut.Core` is a plain `net8.0` library: no WinUI, no Direct3D, no FFmpeg. Every editing rule, the timeline maths, the transitions and the export planning live there, so all of it can be unit-tested.
2. **Backends sit behind interfaces.** Decoding, encoding, compositing and audio output are interfaces in Core (`IFrameSource`, `IAudioSource`, `IFrameSink`, `ICompositor`, `IMediaProbe`). Each phase can swap in a faster backend without touching editing code.
3. **Time is exact.** All timeline times are 64-bit integer *flicks* (1/705,600,000 s). Every common frame rate, including 23.976, 29.97 and 59.94, divides evenly, so there is no floating-point drift across a long edit.
4. **The UI thread only draws.** Decoding, compositing, waveform and thumbnail generation, proxy creation and export all run on background workers. The UI thread receives finished frames and state changes.
5. **Every edit is a command.** Every change to the project goes through `CommandHistory`, which gives unlimited undo/redo, the history panel and dirty tracking for autosave.

---

## 2. Layers

```
┌──────────────────────────────────────────────────────────────────────┐
│ FlowCut.App  (WinUI 3, Windows App SDK, Mica/Acrylic, light/dark)    │
│  Views: MediaBin · Preview · Inspector · Timeline (Win2D) · Export   │
│  Services: PreviewPlayer · AudioOutput (WASAPI/NAudio) · Shortcuts   │
│            Notifications · Settings · RecoveryPrompt                 │
└───────────────▲──────────────────────────────▲───────────────────────┘
                │ EditorSession / events       │ frames (BGRA) / PCM
┌───────────────┴──────────────────────────────┴───────────────────────┐
│ FlowCut.Core  (net8.0, no platform dependencies)                     │
│  Time      RationalTime (flicks) · FrameRate · TimeRange             │
│  Model     Project · Sequence · Track · Clip · MediaAsset · Transition│
│  Editing   TimelineEditor (split/trim/ripple/roll/slip/slide/move)   │
│            Snapper · magnetic main track                             │
│  History   CommandHistory (unlimited undo/redo, labelled steps)      │
│  Rendering FrameEvaluator → Layer list · TransitionMath · Easing     │
│            CpuCompositor (SIMD/parallel software path)               │
│  Audio     AudioMixer (clip gain, fades, mute, track mix)            │
│  Export    ExportPreset(s) · ExportJob · AudioMixPlan                │
│  Persist   ProjectSerializer (.flow JSON, versioned) · Autosave ·    │
│            CrashRecovery                                             │
└───────────────▲──────────────────────────────▲───────────────────────┘
                │ IFrameSource / IAudioSource  │ IFrameSink / IMediaProbe
┌───────────────┴──────────────────────────────┴───────────────────────┐
│ FlowCut.Media (net8.0)                                               │
│  Phase 1: FFmpeg process backend (pipes)                             │
│     FfprobeMediaProbe · FfmpegFrameReader · FfmpegAudioReader        │
│     HardwareEncoderDetector (NVENC/AMF/QSV → software) · FfmpegSink  │
│  Phase 2: FFmpeg.AutoGen in-process backend + D3D11VA zero-copy      │
└──────────────────────────────────────────────────────────────────────┘
┌──────────────────────────────────────────────────────────────────────┐
│ FlowCut.Render.D3D11 (Phase 2) — Direct3D 11 device, texture pool,   │
│  HLSL compute shaders: composite, blend modes, transitions, effects, │
│  color (wheels/curves/HSL/LUT), scopes. Implements ICompositor.      │
├──────────────────────────────────────────────────────────────────────┤
│ FlowCut.AI (Phase 3) — ONNX Runtime + DirectML: Whisper captions,    │
│  scene detection, reframe, segmentation, upscaling, interpolation    │
│ FlowCut.Downloader (Phase 3) — bundled yt-dlp with auto-update       │
└──────────────────────────────────────────────────────────────────────┘
```

---

## 3. Folder structure

```
FlowCut/
├─ FlowCut.sln                      x64 / ARM64 solution
├─ Directory.Build.props            shared C# settings (nullable, LangVersion)
├─ README.md                        build & run instructions
├─ docs/
│  ├─ ARCHITECTURE.md               this file
│  └─ PHASE1.md                     what works, what's next, known limitations
├─ scripts/
│  └─ get-ffmpeg.ps1                downloads FFmpeg into src/FlowCut.App/ffmpeg
├─ src/
│  ├─ FlowCut.Core/                 engine (net8.0, no platform dependencies)
│  │  ├─ Time/Time.cs               Flicks, FrameRate, TimeRange, Timecode
│  │  ├─ Model/Model.cs             Project, Sequence, Track, Clip, MediaAsset, Transition, enums, AspectPreset
│  │  ├─ Editing/TimelineEditor.cs  split/trim/ripple/roll/slip/slide/move/close-gap, Snapper
│  │  ├─ Editing/EditorSession.cs   UI façade: history, magnetic track, selection, playhead, RenderSnapshot
│  │  ├─ History/CommandHistory.cs  unlimited snapshot undo/redo with merge keys
│  │  ├─ Rendering/Evaluator.cs     FrameEvaluator (time → layers), transitions, Easing
│  │  ├─ Rendering/Compositor.cs    BgraFrame, ICompositor, CpuCompositor (blend modes, fast paths)
│  │  ├─ Rendering/FrameRenderer.cs evaluate + decode + composite one frame
│  │  ├─ Audio/AudioMixer.cs        preview mix: volume, fades, mutes
│  │  ├─ Media/MediaInterfaces.cs   IMediaProbe, IFrameSource, IAudioSource, IFrameSink
│  │  ├─ Export/Export.cs           presets, settings, AudioMixPlan, ExportJob (pipelined)
│  │  └─ Persistence/Persistence.cs ProjectSerializer (.flow), RecoveryManager (autosave + crash detection)
│  ├─ FlowCut.Media/                FFmpeg backends (net8.0)
│  │  ├─ Ffmpeg.cs                  FfmpegLocator, ProcessRunner, FfprobeMediaProbe (+ proxy policy)
│  │  ├─ Readers.cs                 FfmpegFrameReader (frame-accurate, HW decode), FfmpegAudioReader
│  │  └─ Encoding.cs                HardwareEncoderDetector, FfmpegArgs, FfmpegEncoderSink,
│  │                                ThumbnailService, ProxyService
│  └─ FlowCut.App/                  WinUI 3 application (Windows only)
│     ├─ App.xaml(.cs)              theme resources, crash hooks
│     ├─ MainWindow.xaml(.cs)       Mica, custom title bar, bin | preview | inspector + timeline,
│     │                             projects, recovery, autosave, shortcuts
│     ├─ MainWindow.Inspector.cs    clip and project inspector
│     ├─ Views/TimelineView.cs      Win2D timeline: tools, trimming, snapping, drag & drop
│     ├─ Views/ExportDialog.cs      export settings, progress, result
│     ├─ Views/Controls.cs          SplitterBar, converters, inspector row helpers
│     ├─ Services/                  PreviewPlayer, AudioOutput (WASAPI), MediaLibrary,
│     │                             settings, shortcuts, notifications, power awareness
│     ├─ Assets/                    icon
│     └─ ffmpeg/                    bundled ffmpeg.exe + ffprobe.exe (from get-ffmpeg.ps1)
└─ tests/
   ├─ FlowCut.Core.Tests/           xUnit, pure engine tests
   └─ FlowCut.Media.Tests/          xUnit integration tests (skipped when FFmpeg is missing)
```

Phase 2 adds `src/FlowCut.Render.D3D11/` and `src/FlowCut.Media.Native/` (the in-process FFmpeg.AutoGen backend). Phase 3 adds `src/FlowCut.AI/`, `src/FlowCut.Downloader/` and `src/FlowCut.Particles/`. Packaging lives in `packaging/FlowCut.Package/`, an MSIX project with x64 and ARM64 builds.

---

## 4. Data model

```
Project
 ├─ Id, Name, Version (schema), Created/Modified
 ├─ Media[]      MediaAsset { Id, Path, Kind, Duration, Width, Height, FrameRate,
 │                            HasVideo, HasAudio, SampleRate, Channels, VideoCodec,
 │                            ProxyPath?, NeedsProxy }
 └─ Sequence     { Width, Height, FrameRate, Background, Magnetic, Tracks[] }
      └─ Track   { Id, Kind (Video|Audio), Name, Muted, Hidden, Locked, Clips[] }
           └─ Clip { Id, MediaId, Start, Duration, SourceIn, Speed,
                     Opacity, BlendMode, Volume, FadeIn, FadeOut,
                     TransitionIn? { Type, Duration, Easing, Direction } }
```

* **Times** (`Start`, `Duration`, `SourceIn`, fades and transition durations) are flicks (`long`).
* **Track order:** video tracks render from index 0 upward, so later tracks sit on top. Video track 0 is the *main track*. When `Sequence.Magnetic` is on, it never holds gaps (CapCut behaviour).
* **Transitions** belong to the *incoming* clip (`TransitionIn`) and are centred on the cut. They need half their length of source handle on each side. When a clip lacks handles, the evaluator holds the edge frame, so a transition never shows black by surprise.
* **`.flow` files** are UTF-8 JSON (`System.Text.Json`, camelCase, enums as strings) with a top-level `formatVersion`. `ProjectSerializer` refuses files from a newer major version and upgrades older ones step by step.

Phase 2 extends `Clip` with `Keyframes` (property → keyframe list with bezier handles), `Effects[]`, `Text`, `Masks[]` and nested `SequenceId` (precomps). These are additive, so Phase 1 files stay readable.

---

## 5. Threading model

| Thread | Work |
|---|---|
| UI (DispatcherQueue) | Input, layout, Win2D timeline drawing, copying finished frames into a `WriteableBitmap` (Phase 1) or presenting a swap chain (Phase 2) |
| Preview worker | Clock → `FrameEvaluator` → fetch source frames → composite → hand off the newest frame (*latest wins*: stale frames are dropped, never queued) |
| Decoder workers | One `FfmpegFrameReader` per active clip, each reading ahead in its own process or thread |
| Audio (WASAPI callback) | Pulls mixed float PCM from `AudioMixer`. The audio clock is the master clock during playback |
| Job pool | Thumbnails, waveforms, proxies and exports. Lower priority, and paused under Efficiency Mode or battery saver |

Edits happen on the UI thread through `EditorSession`. Workers read an **immutable snapshot** of the sequence, which is re-cloned after each command, so they never lock against the UI.

---

## 6. Render pipeline

```
time t ─► FrameEvaluator ─► [Layer, Layer, …] (bottom → top)
             │  each Layer: media + source time, opacity, blend mode,
             │  offset/scale (push/slide), reveal rect (wipe), or solid colour (dips)
             ▼
         IFrameSource.GetFrame(media, sourceTime, maxSize) ─► BgraFrame
             ▼
         ICompositor.Composite(layers, frames) ─► canvas BgraFrame
             ▼
   preview: PreviewPlayer → screen        export: IFrameSink → encoder
```

* **Phase 1:** `CpuCompositor` runs in parallel by row, with contain-fit bilinear scaling, blend modes (Normal, Add, Multiply, Screen, Overlay, Darken, Lighten) and transition geometry. Preview resolution (Full, ½, ¼) scales the canvas, so the cost drops with the square of the scale.
* **Phase 2:** `D3D11Compositor` keeps frames as GPU textures from D3D11VA decode through composite to the encoder (zero-copy). HLSL compute shaders replace the CPU path, and the CPU path remains the fallback and the reference for tests.
* **Render cache (Phase 2):** effect-heavy ranges are rendered to an intra-frame cache. The timeline shows a green bar where a range is cached and a red one where it is not.

---

## 7. Media and hardware acceleration

* **Probe:** `ffprobe` JSON gives duration, streams, codec, rotation and frame rate. Footage needs a proxy when it is HEVC above 4K, any 6K or larger frame, ProRes RAW or BRAW, or a long-GOP 10-bit format.
* **Decode:**
  * Phase 1 pipes `ffmpeg` output as raw BGRA at preview size. It tries `-hwaccel d3d11va` first and falls back to software. A reader decodes forward and restarts with a fast seek when the playhead jumps more than 2 s.
  * Phase 2 moves to in-process FFmpeg.AutoGen with D3D11 texture output, plus Media Foundation for codecs that are only licensed through the OS.
* **Encode:** `HardwareEncoderDetector` asks FFmpeg which encoders exist, then test-encodes one tiny frame with each one. The preference order is NVENC (NVIDIA), then AMF (AMD), then Quick Sync (Intel), then `libx264`/`libx265` in software. A driver that is present but broken fails the test encode, so the app falls back instead of failing the export.

---

## 8. Audio

* Preview: `FfmpegAudioReader` decodes 48 kHz stereo float. `AudioMixer` applies clip volume and fades, honours track mute and sums the tracks. `AudioOutput` plays the result through **WASAPI** shared mode (NAudio), at about 40 ms latency.
* Export: `AudioMixPlan` produces an FFmpeg filter graph (`atrim`/`adelay`/`volume`/`afade`/`amix`) with the same gain and fade maths, so the export sounds like the preview.
* Phase 2–3: waveforms, volume keyframes, EQ, compressor, reverb, noise reduction, ducking, beat detection and voice-over recording.

---

## 9. Persistence, autosave and crash recovery

* **Save:** the app writes to `name.flow.tmp`, then swaps it in with `File.Replace`, so a crash mid-write never corrupts the project.
* **Autosave:** every 60 s while the project is dirty, and on idle, a copy goes to `%LOCALAPPDATA%\FlowCut\Autosave\{projectId}.flow`.
* **Crash detection:** a session marker file (`session.lock`) is created at start-up and deleted on a clean exit. If the marker is still there at the next start-up, the previous run crashed. `CrashRecovery` then offers every autosave that is newer than its project file.

---

## 10. Export

* **Presets:** YouTube 4K, YouTube 1080p, TikTok / Reels / Shorts (1080×1920), Instagram square, Instagram 4:5 and Custom.
* **Phase 1 codecs:** H.264, H.265/HEVC, AV1 (hardware or SVT-AV1) and ProRes 422 HQ.
* **Phase 2:** GIF, PNG sequence, ProRes 4444 with alpha and WebM VP9 with alpha.
* `ExportJob` drives evaluator → compositor → `FfmpegEncoderSink` on a background task, with progress, ETA and cancellation. A Windows toast notification fires when it finishes.
* **Phase 2:** a render queue with several jobs, and background export while editing.

---

## 11. Phase plan

| Area | Phase 1 | Phase 2 | Phase 3 |
|---|---|---|---|
| Project | .flow JSON, autosave, crash recovery, undo/redo + history panel | precomps / nested sequences | templates gallery |
| Media | import, probe, thumbnails, proxy policy | in-process decode, D3D11VA zero-copy, proxy generation UI | — |
| Timeline | tracks, split, trim, ripple delete, roll, slip, slide, move, snapping, magnetic main track, close gaps | speed ramps, reverse, freeze frame, multicam | — |
| Preview | real-time playback, Full/½/¼, J/K/L | D3D11 swap chain, render cache bar | — |
| Transitions | cross dissolve, dip to black/white, fade, wipe, slide, push (duration, easing, direction) | 100+ GPU transitions, hover preview, favourites, user presets | — |
| Motion | opacity, blend modes | keyframes on every property, graph editor, easing presets, motion paths, expressions-lite | — |
| Text and shapes | — | text layers, text animators, shape layers | text on path, 3D text |
| Effects and colour | — | blurs, glow, shake, chromatic aberration, VHS, grain, Lumetri-style wheels/curves/HSL, scopes, .cube LUTs | warp stabiliser |
| Masks and keys | — | rect/ellipse/bezier masks, chroma/luma key | tracked masks, rotoscope, AI background removal |
| Tracking | — | — | point and planar tracking, camera tracking, 2.5D camera |
| Audio | volume, fades, mute, mixed preview and export | waveforms, volume keyframes, EQ, compressor | ducking, beat cuts, voice-over, noise reduction |
| AI | — | — | Whisper captions, silence removal, auto reframe, scene detection, upscale, interpolation |
| Downloader | — | — | bundled yt-dlp with auto-update, formats up to 4K, MP3/M4A, straight into the bin, rights notice |
| Export | H.264/HEVC/AV1/ProRes, HW detection, presets, toast | render queue, background export, GIF/PNG/alpha | — |
| Packaging | unpackaged x64 / ARM64 build | MSIX installer | store-ready signing |

---

### Status (all phases shipped)

Phases 1–3 are implemented; the rows above describe the plan, and the phase reports list what was delivered and what is still open. Not yet done from the plan: the Direct3D 11 compositor and in-process decode, nested sequences, bezier masks, scopes, EQ/compressor, planar and camera tracking, AI background removal, MSIX packaging. Phase 3 analysis lives in `FlowCut.Core/Analysis` (beat detection, ducking, audio sync, point tracking, auto reframe, caption chunking, range cutting) and `FlowCut.Media/Tools.cs` (yt-dlp, whisper.cpp and FFmpeg analysis wrappers).

## 12. Deliberate Phase 1 choices

* **FFmpeg runs as a process with pipes, not in-process through FFmpeg.AutoGen.** The pipe backend is simpler, crash-isolated (a bad file cannot take down the editor) and fully testable. It sits behind `IFrameSource`, so the in-process FFmpeg.AutoGen backend replaces it in Phase 2 without editing-code changes.
* **Compositing runs on the CPU in Phase 1.** `CpuCompositor` is the correctness reference for the D3D11/HLSL compositor in Phase 2, and it remains the fallback on machines without a usable GPU. Real-time 4K preview needs the Phase 2 GPU path. Phase 1 reaches real-time at the ½ and ¼ preview resolutions.
* **Unpackaged first.** Phase 1 runs straight from Visual Studio (F5) without signing certificates. MSIX packaging comes in Phase 2.

## 13. Testing

* `FlowCut.Core.Tests` covers the time maths, every edit operation, the undo/redo invariants, serialization round-trips and versioning, autosave and recovery, the evaluator at transition boundaries, compositor pixel maths, the audio mixer and export planning.
* `FlowCut.Media.Tests` covers probe, frame-accurate decode (using a generated clip whose frame *n* has luma *n·8*), audio decode, encoder detection and an end-to-end export of a two-clip cross-dissolve.
