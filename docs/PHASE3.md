# FlowCut — Phase 3 report (downloader, AI and smart tools)

Everything here lives in the **Get** tab on the left. Long jobs show one progress strip with **Cancel**, and every edit they make is a single **Ctrl+Z**.

## What works

| Tool | How it works |
|---|---|
| **Download from a link** | yt-dlp (fetched from its official GitHub release on first use, updatable from the app). Video up to 4K, merged to MP4 (H.264/AAC preferred so it edits smoothly), or audio as MP3/M4A. Files land in `Videos\FlowCut Downloads` and go straight into the media bin. A permanent notice says to download only content you own or have permission to use and to respect each platform's Terms of Service, and the Download button stays disabled until you tick the permission box. |
| **Auto captions** | whisper.cpp runs on your PC — nothing is uploaded. Tiny / Base / Small models, 9 languages or auto-detect. Words are grouped into readable captions (breaking at pauses and sentence ends) and placed as styled text clips: Clean, Bold yellow, Boxed or Word pop. |
| **Save .srt** | Exports every text clip on the timeline as subtitles. |
| **Remove filler words** | Cuts "um", "uh", "erm"… using the word timings and closes the gaps. |
| **Remove silences** | FFmpeg `silencedetect` with your threshold, minimum length and padding around speech; ripples the timeline. |
| **Split at scene changes** | FFmpeg scene score with a sensitivity slider. |
| **Cut to the beat** | Onset detection + tempo estimate on the selected music; cuts the main track every 1, 2 or 4 beats. |
| **Auto-duck** | Measures speech on all other clips and writes volume keyframes (attack / hold / release) on the music. |
| **Voice-over** | Records the microphone (48 kHz WAV) while the preview plays, then drops it on an audio track at the playhead. |
| **Clean up voice** | High-pass + FFT denoise + loudness normalisation into a new file on an audio track; the original's sound is muted. |
| **Sync by sound** | Lines up a second camera or separate mic recording with the main track by cross-correlating loudness. |
| **Track motion** | Put a title or sticker over something, select it and press Track: FlowCut follows that spot (normalised cross-correlation, adapting template) and writes position keyframes. |
| **Auto reframe** | Switches the canvas to 9:16, 1:1 or 4:5 and pans the clip to keep the action in frame (motion-energy centroid, smoothed). |
| **Smooth slow motion / Upscale** | FFmpeg motion interpolation to 60 fps, or Lanczos + sharpen upscale to 1080p / 4K, swapped in for the clip. |

Engine code is in `src/FlowCut.Core/Analysis` (pure, unit-tested) and `src/FlowCut.Media/Tools.cs` (yt-dlp, whisper.cpp and FFmpeg wrappers, with integration tests that run real FFmpeg).

## Known limitations

* **Internet on first use:** the downloader and the speech engine/models are fetched the first time you use them (yt-dlp ~18 MB, whisper ~5 MB plus a 75–466 MB model).
* **ARM64:** whisper.cpp has no official ARM64 Windows build; install `whisper-cli.exe` yourself and put it on PATH. Everything else works.
* **AI background removal and AI upscaling** (ONNX models) are not included; Upscale is a high-quality classic filter. Chroma key and masks cover green-screen work.
* **Tracking** is point tracking (position). Planar/corner-pin and 3D camera tracking are not done.
* Captions and tracking need clips playing forward at a steady speed.
* Same Phase 2 limits apply: CPU compositing; ramped-speed audio is silent.

## What's next

1. Direct3D 11 compositor (real-time 4K preview, heavy effect stacks).
2. ONNX Runtime + DirectML for background removal and AI upscaling.
3. Planar tracking with corner-pin, tracked masks.
4. Audio for speed ramps, EQ and compressor, nested sequences.
5. MSIX packaging and code signing (removes the SmartScreen warning).
