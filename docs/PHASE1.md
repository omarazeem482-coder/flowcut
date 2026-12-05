# FlowCut — Phase 1 report

**Scope:** project system, media import, timeline, preview playback, cuts, basic transitions and export.

## How Phase 1 was verified

| Layer | Status |
|---|---|
| `FlowCut.Core` (engine) | Compiled and tested: **85 unit tests pass** |
| `FlowCut.Media` (FFmpeg) | Compiled and tested against real FFmpeg: **15 integration tests pass**, including an end-to-end export |
| `FlowCut.App` (WinUI 3) | Written and reviewed by hand, **but not yet compiled or run**: WinUI 3 apps only build on Windows. Expect a few small compile fixes on the first build in Visual Studio |

The tests ran on .NET 8 with FFmpeg 6.1. The end-to-end test builds a project with two clips, a cross-dissolve and a music track, exports it to H.264/AAC, then decodes the result and checks four things:

* the output size and duration
* that the frame at the cut is an even red/blue mix
* that the frames well before and after the cut are pure
* that the music starts at exactly 1 s

## What works

**Project system**
* `.flow` files: versioned JSON with an upgrade path and a clear error for files from newer versions. Clips whose media is missing are cleaned up on load.
* Crash-safe saves (write to a temp file, then swap it in), recent projects, and an unsaved-changes prompt.
* Autosave every 60 s, plus a last-chance autosave on an unhandled exception.
* Crash detection with a recovery prompt on the next start.
* Unlimited undo/redo. Slider drags merge into one step, and the History panel (Pro mode) can jump to any step.

**Media**
* Import by drag-and-drop or file picker: video, audio and images. Phone videos that are rotated are handled.
* Lazy thumbnails, made in the background.
* Automatic proxies for heavy footage (6K+, 10-bit HEVC above 1080p, RAW formats). They are made in the background using the GPU encoder when available.
* Missing files are flagged in the bin and drawn greyed out on the timeline.

**Timeline** (Win2D, GPU drawn)
* Any number of video and audio tracks, with hide, mute and lock (lock is Pro mode only).
* Edits: split (playhead or blade tool), trim, ripple trim, delete, ripple delete, close gap, move between tracks, and Pro-mode **roll, slip and slide**.
* **Magnetic main track** (CapCut behaviour): it never holds gaps, and dropped clips push the others aside.
* Snapping to the playhead and clip edges, with a guide line. Zoom (Ctrl+wheel, slider, zoom to fit) and scrolling.
* Frame-exact time model: integer flicks, with 29.97 and 59.94 fps exact and no drift.

**Preview**
* A background render thread with *latest wins* frame delivery, so the UI never waits on decoding.
* Full, ½ and ¼ resolution. The preview drops to ¼ automatically when Windows battery saver is on.
* WASAPI audio playback, with audio as the master clock.
* J/K/L shuttle (1×, 2×, 4×, 8×), frame stepping and timecode display.

**Transitions**
* Cross dissolve, dip to black, dip to white, wipe, slide and push.
* Each transition has its own duration, easing (linear, in, out, in-out) and direction (wipe, slide and push).
* Transitions are centred on the cut and hold the edge frame when there are no handles, so there is never a surprise black frame.

**Compositing:** opacity and blend modes (Normal, Add, Multiply, Screen, Overlay, Darken, Lighten).

**Export**
* Presets: YouTube 4K and 1080p, TikTok/Reels/Shorts, Instagram square and 4:5, 4K HEVC, and a ProRes 422 HQ master. Custom size, frame rate and bitrate are also available.
* Codecs: H.264, HEVC, AV1 and ProRes.
* **Hardware encoder detection** in the order NVENC, AMF, Quick Sync, Media Foundation, then software. Each candidate is checked with a real test encode, so a broken driver falls back instead of failing the export.
* BT.709 colour tagging and conversion.
* Audio is mixed with the same gains and fades as the preview.
* Rendering and encoding overlap, with progress, ETA and cancellation, and a toast notification when the export finishes.
* A warning when the preset's shape differs from the canvas: the canvas shape is kept rather than stretched.

**UI:** a single window with Mica, a custom title bar and light/dark/system theme. Simple and Pro mode toggle. Resizable panels. Customisable shortcuts in a JSON file.

## Measured performance

These are CPU compositor timings on the 2-core test machine. A typical 8-core desktop should be about 3–4× faster.

| Case | Time per frame |
|---|---|
| 1080p, one opaque clip (copy fast path) | 1.8 ms |
| 1080p, cross-dissolve (2 layers) | 29 ms |
| ½ preview of 1080p, cross-dissolve | 12 ms |
| 4K export, 2 layers | 149 ms |

Real-time 1080p preview is therefore within reach on desktop CPUs. **Real-time 4K preview needs the Phase 2 GPU compositor.**

## Known limitations

1. **The app layer is not yet compiled** (see the verification table). The engine and media layers carry the logic and are tested.
2. **CPU compositing.** 4K preview runs at ½ or ¼ resolution until the Direct3D 11 compositor arrives in Phase 2.
3. **FFmpeg runs through process pipes, not in-process FFmpeg.AutoGen.** This was a deliberate trade-off (see ARCHITECTURE §12):
   * each seek restarts a decoder, so scrubbing far through long-GOP footage costs about 50–150 ms per jump
   * reverse shuttle (J) is choppy
   * audio may click at the very start of a clip the first time it plays
4. Shuttle speeds other than 1× are silent.
5. Clip speed exists in the engine and in export, but has no UI yet; speed ramps come in Phase 2.
6. Waveforms are a placeholder pattern, and clips show one thumbnail repeated rather than a true filmstrip.
7. Dragging a clip does not auto-scroll the timeline at its edges.
8. Background colour is limited to a solid colour, and there are no clip transforms (position, scale): those come with keyframes in Phase 2.
9. The app is unpackaged only. The MSIX installer comes in Phase 2, and the ARM64 build has not been tried.
10. The shortcut editor is the JSON file only.

## Next: Phase 2

* **GPU pipeline:** in-process FFmpeg.AutoGen decode with D3D11VA zero-copy, a Direct3D 11 compositor with HLSL compute shaders, a render cache with the green/red bar, and real-time 4K preview.
* **Keyframes** on every property (position, scale, rotation, opacity, anchor and effect parameters), a graph editor with bezier handles and easing presets (bounce, elastic, overshoot), and motion paths in the preview.
* **Text layers** with animators, and **shape layers**.
* **Effects:** blurs, glow, shake, chromatic aberration, VHS, grain.
* **Colour:** wheels, curves, HSL, scopes and `.cube` LUTs.
* 100+ GPU transitions with hover preview, favourites and user presets.
* Speed ramps with curves, reverse, freeze frame, and nested sequences (precomps).
* Real waveforms, volume keyframes, EQ and a compressor.
* A render queue, background export, GIF, PNG sequence and alpha formats.
* MSIX packaging (x64 and ARM64), and an in-app shortcut editor.
