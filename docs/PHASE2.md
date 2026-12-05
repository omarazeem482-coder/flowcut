# FlowCut — Phase 2 report (motion, text, effects, colour)

## How Phase 2 was verified

* 144 engine tests and 24 FFmpeg integration tests pass (`FlowCut.Core.Tests`, `FlowCut.Media.Tests`), covering every Phase 1, 2 and 3 feature that doesn't need a screen.
* GitHub Actions builds, tests and packages x64 and ARM64 on every push, and publishes `FlowCut-Setup-x64.exe` / `FlowCut-Setup-ARM64.exe` as a release when everything passes.

## What works

* **Keyframes on every property:** position, scale, rotation, opacity, anchor point, volume, speed, shape trim and every effect parameter. Stopwatch / add-key / remove-key buttons sit next to each control in the Inspector, and the timeline shows key diamonds.
* **Easing:** linear, ease in/out, hold, overshoot, bounce, elastic and custom bezier, with a **graph editor** that has draggable bezier handles.
* **Preview handles:** drag to move, corner to scale, top handle to rotate, and a motion-path line with key dots when position is animated.
* **Layers:** text (font, size, colour, outline, shadow, background box, alignment; typewriter / fade by letter or word / slide-up-by-line animators), shapes (rectangle, rounded, ellipse with trim paths and a repeater), solid colours, adjustment layers and particles (snow, sparks, dust, confetti, bubbles).
* **21 effects:** Gaussian / directional / radial blur, glow, sharpen, chromatic aberration, VHS, grain, wave warp, vignette, lens flare, colour correction, colour wheels, curves, HSL secondary, `.cube` LUTs, chroma key, luma key, invert, mosaic. Effects stack, reorder and animate.
* **Masks:** rectangle and ellipse with feather, expansion, invert and opacity.
* **Blend modes:** normal, add, multiply, screen, overlay, soft light, difference.
* **19 transitions:** dissolve, dips, fades, wipe, slide, push, zoom in/out, spin, whip pan, shake, glitch, RGB split, light leak, film burn, ink, flip, blur dissolve and iris.
* **Speed:** constant speed, speed-ramp presets (Montage, Hero, Bullet, Flash in) with keyframable curves, reverse and freeze frame.
* **Export formats:** adds ProRes 4444 and WebM VP9 with alpha, GIF (palette-optimised) and PNG sequence. Volume keyframes and reversed audio are exported.

## Known limitations

* Compositing still runs on the CPU (`CpuCompositor`). Preview is real-time at ½ and ¼ resolution for typical 1080p edits; heavy effect stacks or 4K need the planned Direct3D 11 compositor.
* Audio of speed-ramped clips is silent in preview and export; reversed audio is silent in preview (exported correctly).
* Bezier (pen-drawn) masks, nested sequences, scopes, EQ/compressor and MSIX packaging are not done yet.
