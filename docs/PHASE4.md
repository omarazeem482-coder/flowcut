# FlowCut — Phase 4 report (pro compositing and creator upgrades)

Everything below is covered by the automated tests (178 engine + 26 FFmpeg integration tests) except where marked *UI only*. GitHub Actions builds, tests and packages every push.

## What's new

### Timeline and workflow
* **Null objects and parenting.** Elements › Null object, then Inspector › Parent. Children follow the parent's move, rotation and scale. Chains work, and loops are refused.
* **Precomps (nested compositions).** Right-click a clip › *Precompose clip* or *Precompose everything here*. Double-click a precomp to open it, and use *Back to main timeline* to return. Undo, saving and export all include precomps.
* **Markers.** Press **M** to add one; **Shift+M** and **Ctrl+M** jump between them. Right-click the ruler to remove or clear markers. Clips snap to markers. *AI tools › Smart cuts › Add beat markers* marks every beat of a song.
* **RAM preview.** Press **Ctrl+Enter** or the **RAM** button to render ahead into memory (up to about 2 GB), then play smoothly. A green bar shows what's cached, and any edit clears it.

### Motion and animation
* **Expressions** on every animatable property (the **ƒx** button). Available: `wiggle()`, `loopOut()` / `loopIn()` (cycle, ping-pong, offset, continue), `valueAtTime()`, `layer("Name").x`, math, conditions, `linear()`, `ease()` and `random()`. One-click **behaviours** (Wiggle, Drift, Jitter, Loop, Ping-pong, Spin, Pulse, Blink) cover the no-code side. Errors are shown in the editor, and the property keeps its keyframed value while there's an error.
* **3D layers** (Inspector › 3D layer) have Z position and X/Y rotation, with real perspective. A **Camera** (Elements › Camera) adds dolly, pan, tilt, roll, zoom and **depth of field**. Nearer 3D layers draw over farther ones.
* **Drop shadow** effect: distance, angle, softness and opacity. It works on 2D and 3D layers.
* **Speed ramps and reverse now have sound** in preview and export.

### Creator tools
* **Download** and **Captions** now have their own tabs.
  * The downloader takes several links at once, can download just part of a video, whole playlists and subtitles, and can open its folder. yt-dlp is now built into the installer. It still always shows the notice to download only content you own or have permission to use and to respect each platform's Terms of Service, and requires the permission tick.
  * Captions come in 10 looks, including **karaoke highlight** and one-word-at-a-time. You can pick any font, position and size, restyle captions afterwards, and import .srt files. 15 languages are offered, and the speech engine is bundled.
* **57 font families**: Anton, Bebas Neue, Montserrat, Poppins, Bangers, Pacifico, Permanent Marker, Cinzel, Press Start 2P, Arabic fonts (Cairo, Tajawal, Lalezar, Amiri, El Messiri, Changa) and more. They're installed for your Windows user, shown in their own style in the font picker and the Text tab gallery, and used by 15 text presets.
* **One-click AI background removal** (AI tools tab). It runs on the graphics card through ONNX Runtime + DirectML, with a processor fallback.
  * There are three models: *People*, *Anything* and *Quick*.
  * You can set edge softness, grow or shrink the edge, and reduce flicker.
  * The result is a transparent ProRes 4444 copy (or a PNG for pictures) that replaces the clip.
* **Sound-effects library** (Elements tab): 12 sounds synthesised by FlowCut, so there are no licences to worry about. They include whoosh, swoosh, riser, impact, bass drop, pop, click, ding, notification, glitch, shutter and typing.

### Compositing and VFX
* **Pen-tool masks.** Click points on the preview and drag for curves. Click the first point or press Enter to close; Esc cancels. You can drag points afterwards. Feather, expansion, invert and opacity work as for the other masks.
* **Track mattes**: alpha, alpha inverted, luma and luma inverted, using the layer on the track above, which is then hidden.
* **Corner pin** (Inspector) with draggable pins, plus **planar tracking** (AI tools › Motion › Planar track). Put the pins on a screen's or sign's corners and FlowCut follows them through the shot.
* **Custom shaders.**
  * Write a pixel effect in HLSL; GLSL names like `vec2`, `mix` and `fract` work too.
  * It's compiled by Windows' own shader compiler and runs on the graphics card in both preview and export.
  * Six examples are included: ripple, duotone, scanlines, kaleidoscope, pixelate wave and RGB shift.

### Performance
* **Graphics-card preview** (View › Use graphics card for preview).
  * Layers are combined on the graphics card through Win2D / Direct2D, covering transforms, opacity, blend modes, blur, reveals and 3D perspective.
  * Frames with adjustment layers, ink/iris transitions, mattes or shadows are drawn by the processor, as is anything after a graphics-card error.
  * Export always uses the exact processor path.
* Fixed: colour solids had soft, smeared edges.

## Known limitations
* **Not possible here**, as explained in the chat:
  * cloud sync with phones (there's no mobile app; keep projects in a OneDrive folder to sync PCs)
  * third-party plugins like Sapphire or Twixtor
  * direct upload to TikTok or YouTube (needs approved developer accounts)
  * AI vocal isolation (models are too large for now)
* 3D: there are no lights or cast shadows (only drop shadows), and 3D layers don't intersect each other.
* Precomps: sound inside a precomp isn't heard. Keep music and voice on the main timeline.
* The graphics-card preview still decodes video through FFmpeg processes and reads the finished frame back to show it. A fully on-card pipeline (D3D11 decode → display) would be the next speed step.
* Planar tracking follows four points. It works best on sharp corners and is not a full surface solver like Mocha.
* Expressions are a FlowCut language that looks like After Effects', not full JavaScript.
* *UI only:* the pen tool, corner-pin dragging, RAM-preview playback, custom-shader compiling and background removal need a Windows PC to run. Their engine parts are tested, but the screens were not clicked through by a person.
