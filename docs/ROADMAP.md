# osu-godot Implementation Roadmap

## Verification Philosophy

Every engineering milestone in **osu-godot** is gated by deterministic **build, runtime, and visual parity exit criteria** executed directly inside **Godot 4.7+ Mono** (`Forward+` / `Mobile` over Vulkan, D3D12, or Metal with `rendering/driver/threads/thread_model = Single-Safe` and `audio/driver/driver = "Dummy"`):

- **Phases 0–4 (Framework Backend Bring-Up)** validate `osu.Framework` drawables, shaders, offscreen framebuffers, `Path` SDF rendering, `FFmpeg` YUV420P video, `ManagedBass` audio, and `ISDLWindow` input/IME inside Godot 4.7+.
- **Phases 5–7 (Full osu!lazer Integration & Polish)** are validated directly against **`hosts/osu.Godot`** running `OsuGameGodot` (and `TournamentGame`) with real `.osz` beatmaps, legacy/Argon skins, storyboards, background videos, `Realm` v53+ persistence, and all four official rulesets (`osu!`, `osu!taiko`, `osu!catch`, `osu!mania`).

---

## Critical Path & Phase Dependencies

```mermaid
flowchart LR
    P0["Phase 0: Solution, SDK Isolation,\nUpstream Seams & Native DLL Resolver"]
    P1["Phase 1: GodotGameHost, Hybrid 1000 Hz\nThreadRunner & Empty Texture2Drd"]
    P2["Phase 2: Veldrid.SPIRV -> RDShaderSpirV,\nFrameCommandBuffer, Atlas & 2D UI"]
    P3["Phase 3: FrameBuffers (RGBA8 & R16F),\nStencil, Slider Path, SSBO & YUV Video"]
    P4["Phase 4: Full ISDLWindow Input, Relative\nMouse, CJK IME, Tablet & ManagedBass"]
    P5["Phase 5: OsuGameGodot Boot, ALC Rulesets,\nRealm DB, Intro, Menus & .osz Import"]
    P6["Phase 6: 4-Ruleset Gameplay, Storyboards,\nSkins, Beatmap Editor & Online/SignalR"]
    P7["Phase 7: Tier-2 RD Binary Cache, Multi-API\n(VK/D3D12/Metal) & Export Packaging"]

    P0 --> P1
    P1 --> P2
    P2 --> P3
    P1 --> P4
    P3 --> P5
    P4 --> P5
    P5 --> P6
    P6 --> P7
```

*Parallelism Note*: **Phase 4** (Windowing, `ISDLWindow` Input/IME, `OpenTabletDriver`, and `ManagedBass` audio device lifecycle) depends only on Phase 1's `GodotGameHost` and `GodotWindow` shell, so it can be developed **in parallel** with Phases 2–3 (GPU rendering pipeline).

---

## Phase 0: Workspace, `.NET 10` Build Topology, Upstream Seams & Native Resolver

### Objective
Establish the SDK-isolated `.NET 10` (`LangVersion 14.0`) + `Godot.NET.Sdk 4.7.2` solution structure, configure upstream Git submodules under `submodules/` with reproducible patches under `patches/`, and verify deterministic P/Invoke loading for all retained native libraries inside Godot's `PluginLoadContext`.

### Scope & Deliverables
- Create `osu-godot.sln`, `Directory.Build.props` (`net10.0`, `LangVersion=14.0`, `AllowUnsafeBlocks=true`, `Nullable=enable`), and `nuget.config` (mapping NuGet.org + local `GodotSharp/Tools/nupkgs` fallback).
- Apply the surgical upstream hooks documented in [ARCHITECTURE.md §3.4](ARCHITECTURE.md#34-surgical-upstream-modification-footprint-osuframework--osugame):
  1. `[assembly: InternalsVisibleTo("osu.Framework.Godot")]` and `[assembly: InternalsVisibleTo("osu.Godot")]` in `osu.Framework/Properties/AssemblyInfo.cs`.
  2. Hosted-CLR null/empty guards in `osu.Framework/RuntimeInfo.cs` (`EntryAssembly` null fallback and writable `StartupDirectory`).
  3. `protected virtual bool ExternalMainLoop => false;` + `ShutdownExternalMainLoop()` in `osu.Framework/Platform/GameHost.cs`.
  4. Widen `StableStorage` constructor parameter from `DesktopGameHost` to `GameHost` in `osu.Game/IO/StableStorage.cs`.
- Create `src/osu.Framework.Godot/osu.Framework.Godot.csproj` (`Microsoft.NET.Sdk`, `net10.0`, referencing `GodotSharp 4.7.2` and `osu.Framework` — zero `Godot.SourceGenerators`).
- Implement `GodotNativeLibraryResolver` + MSBuild native asset copy target for `ManagedBass` (`bass`, `bass_fx`, `bassmix`, `basswasapi`), `Realm` (`realm-wrappers`), `SQLitePCLRaw` (`e_sqlite3`), `FFmpeg.AutoGen` (`avutil-56`, `avcodec-58`, `avformat-58`, `swscale-5`), `StbiSharp` (`stbi`), and `ppy.Veldrid.SPIRV` (`veldrid-spirv`).

### Technical Dependencies
- `.NET 10 SDK` (`10.0.x`), Godot Engine `4.7.2-stable` Mono (`win64` / `linux-x64` / `macos`), upstream `osu`, `osu-framework`, and `osu-resources` Git submodules under `submodules/` patched via `scripts/setup-submodules.ps1` (`.sh`).

### Runtime / Visual Exit Criteria
- `dotnet build osu-godot.sln` succeeds with zero errors and zero Roslyn source-generator conflicts between `ppy.osu.Framework.SourceGeneration` and `Godot.SourceGenerators`.
- Launching `hosts/osu.Godot` in Godot 4.7.2 confirms `.NET 10` runtime roll-forward (`Environment.Version.Major == 10`), non-null `RenderingServer.GetRenderingDevice()`, non-null `RuntimeInfo.EntryAssembly`, and clean P/Invoke smoke calls into `Bass.Version`, `SpirvCompilation`, `FFmpeg` `avutil_version()`, and `Realm` native bindings with zero `DllNotFoundException`.

---

## Phase 1: `GodotGameHost`, Hybrid 1000 Hz `ThreadRunner` & Empty `Texture2Drd` Presentation

### Objective
Invert `GameHost.Run()` into a non-blocking Godot `Node` lifecycle, support both `ExecutionMode.SingleThread` and competitive 1000 Hz `ExecutionMode.MultiThreaded` (`AudioThread` + `UpdateThread` background threads with main-thread-pinned `InputThread` + `DrawThread`), and present a live Main `RenderingDevice` faux backbuffer via `Texture2Drd`.

### Scope & Deliverables
- **`GodotGameHost : GameHost`**: Storage resolution (`DesktopStorage`), `NamedPipeIpcProvider` single-instance support, `ExternalMainLoop => true`, `CanExit => true`, `FrameSync` -> `DisplayServer.WindowSetVsyncMode` + `Engine.MaxFps` synchronization.
- **`GodotThreadRunner : ThreadRunner`**: Sequential execution in `SingleThread` mode; hybrid execution in `MultiThreaded` mode (dedicated 1000 Hz `AudioThread` and `UpdateThread` publishing `TripleBuffer<DrawNode>`, while `InputThread` and `DrawThread` tick non-blockingly inside Godot's `_Process`).
- **`SynchronizationContext` Guard**: Save and restore Godot's main-thread `GodotSynchronizationContext` around every `PumpMainLoopStep()` call while preserving `GameThreadSynchronizationContext` on the background `UpdateThread`.
- **Faux Backbuffer & `Texture2Drd` Stage**: Allocate `R8G8B8A8Unorm` color + `D24UnormS8Uint` (fallback `D32SfloatS8Uint`) depth-stencil RD attachments, bind `colorRid` to `Godot.Texture2Drd` on a fullscreen `TextureRect`, clear the backbuffer via `RenderingServer.CallOnRenderThread` each frame, and handle dynamic window resize + clean RID disposal in `_ExitTree()`.

### Technical Dependencies
- Phase 0 workspace and `hosts/osu.Godot`.

### Runtime / Visual Exit Criteria
- A minimal `osu.Framework.Game` hosted inside Godot 4.7+ boots non-blockingly, ticks `UpdateFrame()` and `DrawFrame()`, and displays an animated background clear color through `Texture2Drd` at VSync refresh rate and at uncapped `FrameSync.Limit4x` / `Unlimited` (1000 Hz cap).
- Switching `FrameworkSetting.ExecutionMode` live between `SingleThread` and `MultiThreaded` transitions cleanly without deadlocks, `ERR_RENDER_THREAD_GUARD` errors, or broken Godot `ToSignal` continuations.
- Resizing and closing the Godot window (both via OS close button and `Host.Exit()`) resizes the RD backbuffer cleanly and terminates all background `GameThread`s within <100 ms.

---

## Phase 2: `GodotShader` (SPIR-V), Two-Phase `FrameCommandBuffer`, `TextureAtlas` & 2D Drawables

### Objective
Bring up the core 2D GPU rendering pipeline on Godot's Main `RenderingDevice` — compiling unmodified `osu.Framework` GLSL shaders to SPIR-V, recording two-phase buffer uploads and draw lists, uploading sub-rect `TextureAtlas` pages, and rendering standard `osu.Framework` UI hierarchies.

### Scope & Deliverables
- **`GodotShaderPart` & `GodotShader`**: Preprocess `Internal/sh_Compatibility.h`, `sh_GlobalUniforms.h`, `#include`s, `sh_Vertex_Output.h`, and clean `sh_Fragment_Output.h` (**omitting** `VeldridShaderPart.WithPassthroughInput` so `fragment_output_mask == 0x1`); normalize joint VS+FS descriptor sets; compile via `ShaderCompilationStore` (`ppy.Veldrid.SPIRV`) into `RDShaderSpirV` -> `rd.ShaderCreateFromSpirV`.
- **`GodotRenderer` CoreFlags & Vertex Formats**: Set `IsDepthRangeZeroToOne => true`, `IsUvOriginTopLeft => true`, `IsClipSpaceYInverted => true`; reflect `[VertexMember]` structs (`TexturedVertex2D`, `UncolouredVertex2D`, `Vertex2D`, `TexturedVertex3D`, `ParticleVertex2D`, `TimedTexturedVertex2D`) into cached `rd.VertexFormatCreate` IDs.
- **Two-Phase `FrameCommandBuffer`**:
  - Phase 1 (outside `DrawList`): Full `rd.TextureUpdate` + sub-rect power-of-two staging `rd.TextureCopy` (for `TextureAtlas` and `FontStore` glyphs); single bulk `rd.BufferUpdate` for the frame's dynamic vertex arena; content-hashed size-bucketed pooled `UniformBuffer` RIDs (`g_GlobalUniforms` + user UBO blocks).
  - Phase 2 (`DrawList` replay): Lazy `DrawListBegin` / `DrawListEnd`, viewport switch pass-splitting with `DrawFlags.DefaultAll`, clamped dynamic scissor (`DrawListEnableScissor` / `DisableScissor`), `DrawListBindVertexBuffersFormat` byte offsets, shared static Quad/Linear `Uint16` index buffers, `GodotPsoCache` (including `BlendingMask.None` for osu!'s front-to-back opaque pre-pass!), and reverse-indexed `GodotUniformSetCache`.

### Technical Dependencies
- Phase 1 `GodotRenderer` shell and `Texture2Drd` presentation.

### Runtime / Visual Exit Criteria
- The Godot backend renders rotated/scaled `Box`es, `Sprite`s packed into `TextureAtlas`, `SpriteText` (`Roboto` / `SharpFNT` glyphs), nested `Container`s with `Masking = true`, `CornerRadius`, `CornerExponent`, `BorderThickness`, gradient `BorderColour`, additive/alpha blending, and `CircularContainer`.
- Both osu!'s front-to-back opaque depth pre-pass (`BypassFrontToBackPass = false`) and single-pass mode (`BypassFrontToBackPass = true`) render identically with zero Vulkan validation errors and zero descriptor leaks over 10,000 frames.

---

## Phase 3: Offscreen `FrameBuffer`s (`RGBA8` & `R16Sfloat`), Stencil, Slider `Path`, SSBO & Video

### Objective
Complete all advanced GPU features required by osu! gameplay, Argon UI, and beatmap backgrounds: offscreen `GodotFrameBuffer` ping-ponging, `R16Sfloat` + `D16Unorm` slider `Path` SDF pre-pass, 8-bit stencil masking, `StorageBuffer` (`SSBO`) bindings, GPU mipmap downsample chains, and 3-plane YUV420P `FFmpeg` video textures.

### Scope & Deliverables
- **`GodotFrameBuffer : IFrameBuffer`**: Support `R8G8B8A8Unorm`, `R16Sfloat` (`TexturePixelFormat.R16Float`), and `R8Unorm` color attachments paired with optional `D16Unorm`, `D32Sfloat`, `D24UnormS8Uint`, or `D32SfloatS8Uint` depth-stencil attachments; automatic read/write hazard unbinding and `UniformSet` cache invalidation on resize/dispose.
- **Stencil State Integration**: Map `StencilInfo` (`StencilTest`, `TestValue`, `Mask`, `TestFunction`, pass/fail ops) into `RDPipelineDepthStencilState` and `PsoKey`.
- **`GodotShaderStorageBufferObject<TData>`**: Pool and version `rd.StorageBufferCreate` RIDs (`RDUniformType.StorageBuffer`) so mid-frame SSBO updates never suffer from RDG `BufferUpdate` reordering.
- **`GodotMipmapGenerator`**: Per-mip `TextureCreateSharedFromSlice` + fullscreen-triangle bilinear downsample chain up to `IRenderer.MAX_MIPMAP_LEVELS = 3` for `!manualMipmaps` textures.
- **`GodotVideoTexture` (`FFmpeg.AutoGen`)**: Allocate 3 `R8Unorm` RD plane textures (`Y`, `U`, `V`), repack strided `AVFrame->linesize[i]` rows into tight upload buffers in Phase 1, and bind all 3 planes across consecutive texture units (`0, 1, 2`) for `sh_yuv2rgb.h`.
- **`TakeScreenshot()`**: Implement `GodotRenderer.TakeScreenshot()` via `rd.TextureGetData(fauxBackbufferColorRid, 0)` -> `Image<Rgba32>`.

### Technical Dependencies
- Phase 2 rendering pipeline and Phase 0 `FFmpeg` native library resolution.

### Runtime / Visual Exit Criteria
- The Godot backend renders:
  1. Overlapping self-intersecting `SmoothPath` / osu!-style slider curves (`Path.cs` using `R16Sfloat` + `D16Unorm` offscreen SDF pre-pass and `sh_Path.fs` gradient mapping) with crisp antialiasing and zero seam artifacts.
  2. Nested `BufferedContainer`s with Gaussian blur (`sh_Blur.fs`), `FrameBufferScale`, and stencil/alpha masking.
  3. Live 60 FPS `.mp4` / `.avi` video playback via `VideoSprite` (`VideoDecoder` -> `GodotVideoTexture` -> `sh_Video.fs` YUV-to-RGB) with accurate BT.601/BT.709 colors and zero row-stride skew on non-multiple-of-64 resolutions.
  4. `Host.TakeScreenshotAsync()` produces a pixel-accurate, right-side-up PNG matching the window display.

---

## Phase 4: Full `ISDLWindow` Input, Relative Mouse, CJK IME, Tablet & `ManagedBass` Audio

### Objective
Deliver competitive rhythm-game input and audio parity by wiring Godot 4.7's `DisplayServer`, `Window`, and `InputEvent` APIs to `GodotWindow : ISDLWindow`, enabling every upstream `osu.Framework` input handler, IME text composition, file drag-and-drop, and dedicated 1000 Hz `ManagedBass` audio.

### Scope & Deliverables
- **`GodotWindow : ISDLWindow` Window & Display Management**: Multi-monitor enumeration (`Displays`, `PrimaryDisplay`, `CurrentDisplayBindable`, `CurrentDisplayMode`), `WindowMode` (`Windowed`, `Borderless`, `Fullscreen`), `WindowState`, DPI `Scale`, window icon (`SetIconFromStream`), and screen-suspension lock (`DisplayServer.ScreenSetKeepOn`).
- **Complete Input Event Bridge**:
  - Layout-independent `PhysicalKeycode` -> `osuTK.Input.Key` mapping + `ReadableKeyCombinationProvider` display names.
  - High-precision mouse buttons, scroll wheel (`InputEventMouseButton` + `InputEventPanGesture`), cursor confinement (`CursorState.Confined` + `CursorConfineRect`), and **Relative Mouse Mode** (`Input.MouseModeEnum.Captured` + `Input.WarpMouse` feedback) driving `MouseHandler.Sensitivity`.
  - Multi-touch (`InputEventScreenTouch` / `ScreenDrag` -> `TouchHandler`), Gamepad (`InputEventJoypadButton` / `JoypadMotion` -> `JoystickHandler`), and `GodotPenHandler` (stylus pressure/tilt).
  - Verify unmodified `OpenTabletDriverHandler` and `MidiHandler` against `GodotWindow`.
- **CJK IME, Clipboard & File Drag-and-Drop**:
  - `DisplayServer.WindowSetImeActive` / `WindowSetImePosition` + `NotificationOsImeUpdate` (`ImeGetText`, `ImeGetSelection` -> `TextEditing`) + Unicode `TextInput`.
  - `GodotClipboard` (UTF-8 text + `Image<Rgba32>` <-> `Godot.Image` clipboard paste/copy).
  - `Viewport.FilesDropped` -> `IWindow.DragDrop` + `OS.ShellOpen` / `OS.ShellShowInFileManager`.
- **`ManagedBass` + WASAPI Audio Verification**: Verify `AudioThread` device enumeration, hot-plug device switching, `BassWasapi` experimental low-latency mode (with Godot `audio/driver/driver = "Dummy"` ensuring zero device lock conflicts), track pitch/tempo (`BassFx`), and 64-channel concurrent hitsound `Sample` playback.

### Technical Dependencies
- Phase 1 `GodotGameHost` and `GodotWindow` shell.

### Runtime / Visual Exit Criteria
- Interactive input & audio verification inside `hosts/osu.Godot` confirms:
  - Sub-pixel relative mouse movement with sensitivity multipliers (`0.5x` – `2.0x`), cursor confinement, and seamless focus alt-tab release/recapture.
  - Chinese/Japanese/Korean IME candidate window tracks `TextBox` caret coordinates and renders live composition underline + committed text without double-typing ASCII keys.
  - Dragging a file onto the Godot window fires `DragDrop` with the exact OS path; clipboard text and image paste (`Ctrl+V`) both succeed.
  - `ManagedBass` plays a streaming MP3/OGG track with real-time `Tempo` (`1.5x` DoubleTime) and `Frequency` (`1.5x` Nightcore) modulation alongside rapid-fire hitsound samples with zero crackles or WASAPI contention.

---

## Phase 5: `hosts/osu.Godot` Boot, `PluginLoadContext` Rulesets, `Realm` DB & Menus

### Objective
Boot the complete **osu!lazer** application (`OsuGameGodot : OsuGame`) inside `hosts/osu.Godot`, initializing `Realm` schema v53+, `osu-resources`, all four rulesets inside Godot's `PluginLoadContext`, IPC, intro animations, main menu, settings overlay, and beatmap/skin archive import.

### Scope & Deliverables
- **`hosts/osu.Godot` Project**: `osu.Godot.csproj` (`Godot.NET.Sdk/4.7.2`, `net10.0`), `project.godot`, `Main.tscn`, `OsuGodotBootstrap.cs`, `GodotOsuHostNode.cs`, and `OsuGameGodot.cs` (`GodotBatteryInfo`, `NoActionUpdateManager`, `StableStorage`, `NamedPipeIpcProvider` + `LegacyTcpIpcProvider`, `DiscordRichPresence`, `HighPerformanceSessionManager`, `GameplayWinKeyBlocker`).
- **`PluginLoadContext` Ruleset & Custom Plugin Loader**: Preload `osu.Game.Rulesets.{Osu,Taiko,Catch,Mania}` into `PluginLoadContext` in `OsuGodotBootstrap` and wire ALC-aware `LoadFromAssemblyPath` for custom `<storage>/rulesets/*.dll` plugins.
- **Shader Audit Across All `osu.Game.Resources/Shaders`**: Compile and verify every custom osu! shader (`sh_ArgonBarPath`, `sh_ArgonBarPathBackground`, `sh_CursorTrail`, `sh_Flashlight`, `sh_Ghost`, `sh_LegacyComboFire`, `sh_LogoAnimation`, `sh_RankedPlayBackground`, `sh_SpinnerGlow`, `sh_TriangleBorder`).

### Technical Dependencies
- Phases 2, 3, and 4 complete.

### Runtime / Visual Exit Criteria
- Launching `hosts/osu.Godot` (via `godot.exe --path hosts/osu.Godot` or `F5` in Godot Editor) plays the osu!lazer intro sequence (`Triangles` / `Circles` / `Argon` logo animation with `sh_LogoAnimation.fs` and audio track) into the interactive Main Menu at full framerate.
- `Realm` database (`client.realm`) initializes cleanly on `UpdateThread`, populates bundled default beatmaps/skins from `osu.Game.Resources`, and registers all 4 rulesets (`osu!`, `osu!taiko`, `osu!catch`, `osu!mania`) in the top toolbar selector.
- Drag-and-dropping `.osz` beatmap archives and `.osk` skin archives onto the Godot window imports them via `Realm` and displays them in Song Select v2 with album art, preview audio, and difficulty star ratings.

---

## Phase 6: Four-Ruleset Gameplay, Storyboards, Skins, Beatmap Editor & Online

### Objective
Verify full end-to-end gameplay, visual effects, skinning, editing, replay playback, and online connectivity across all osu!lazer subsystems.

### Scope & Deliverables
- **All 4 Official Rulesets + Mods**:
  - `osu!`: Hit circles, stacked notes, multi-curve sliders (`Path` SDF + slider ticks/reverse arrows), spinners (`sh_SpinnerGlow.fs`), cursor trail (`sh_CursorTrail.vs`), `Flashlight` mod (`sh_Flashlight.h`), `Hidden`, `DoubleTime`/`Nightcore`, `HardRock`, `BarrelRoll` (rotated playfield `BufferedContainer`).
  - `osu!taiko`: Scrolling drum roll/hit stream, swell spinner, dual-key input latency.
  - `osu!catch`: Catcher plate physics, hyperdash afterimages, fruit/droplet batching.
  - `osu!mania`: Multi-column scrolling stage (4K–10K+), hold-note masking, simultaneous chord judgement at 1000 Hz `UpdateThread` + MIDI keyboard input.
- **Storyboards, Background Video & Legacy Skins**: Verify high-sprite-count `.osb` storyboards (additive blending, sprite loops/triggers), synchronized beatmap background videos (`GodotVideoTexture`), and Legacy Combo Fire (`sh_LegacyComboFire.fs` multi-texture sets 1–3).
- **Beatmap Editor, Skin Editor & Replays**: Verify waveform rendering, timeline snapping, hit-object placement, clipboard copy/paste, `.osr` replay import/export, and results screen PP calculation.
- **Online API & SignalR**: Verify OAuth login, beatmap listing/direct download, leaderboards, Spectator streaming (`OnlineSpectatorClient`), and Realtime Multiplayer (`OnlineMultiplayerClient`).

### Technical Dependencies
- Phase 5 `OsuGameGodot` host.

### Runtime / Visual Exit Criteria
- Complete full playthroughs (manual play and `Autoplay` mod) of complex beatmaps across all 4 rulesets — including a heavy storyboard + background video beatmap and `Flashlight` + `BarrelRoll` mod combinations — with 0 unhandled exceptions, 0 RD validation errors, accurate audio-visual offset sync, and persistent `ScoreInfo` records saved to `Realm`.
- Open a beatmap in the Editor, modify hit objects and timing points, save/export `.osz`, and play back a saved `.osr` replay with identical judgement results.

---

## Phase 7: Tier-2 RD Binary Shader Cache, Multi-API Validation & Godot Export Packaging

### Objective
Eliminate cold-boot shader compilation stutter, tune long-session VRAM/descriptor memory stability, verify cross-API rendering (Vulkan, Direct3D 12, Metal), verify `--tournament` mode, and deliver turnkey Godot standalone export packaging.

### Scope & Deliverables
- **Tier-2 Godot Native Shader Binary Cache**: Persist `rd.ShaderCompileBinaryFromSpirV` native containers (`Vulkan` SPIR-V / `D3D12` DXIL / `Metal` MSL) under `<CacheStorage>/godot_rd_shaders/<driver>/` and load via `rd.ShaderCreateFromBytecode` on subsequent launches.
- **Descriptor & Arena Pool Telemetry**: Expose `GlobalStatistics` counters under `"GodotRenderer"` (Active PSOs, Cached UniformSets, Pooled UBOs, Frame VB Arena KiB, DrawLists/frame, Texture Uploads/frame) visible in osu!'s built-in `Ctrl+F11` performance overlay!
- **Multi-Driver Matrix & `TournamentGame`**: Test `--rendering-driver vulkan` and `--rendering-driver d3d12` on Windows, `--rendering-driver vulkan` on Linux, and `--rendering-driver metal` on macOS, plus `--tournament` (`osu.Game.Tournament`) multi-client bracket view.
- **Export Automation**: Godot `export_presets.cfg` + `EditorExportPlugin` bundling `.NET 10` assemblies and platform-specific `NativeLibs` (`bass*`, `avcodec*`, `realm-wrappers`, `e_sqlite3`, `veldrid-spirv`) into self-contained desktop builds.

### Technical Dependencies
- Phase 6 feature-complete `osu.Godot`.

### Runtime / Visual Exit Criteria
- Second-boot time to osu! Main Menu matches native `osu.Desktop` (<1.5 s shader load overhead), with steady-state gameplay sustaining stable VRAM and zero `UniformSet` / pooled buffer growth over a 60-minute continuous `Autoplay` soak test.
- Visual output matches across Vulkan and Direct3D 12 (`--rendering-driver d3d12`) on Windows (confirming NDC Y-flip, depth `[0, 1]`, and `R16Sfloat` slider SDF parity).
- An exported standalone `osu-godot.exe` runs outside the Godot Editor on a clean directory with full audio, video, Realm DB, and ruleset support.

---

## Technical Risk Register

| Risk / Hazard | Severity | Symptom if Unmitigated | Concrete Architectural Mitigation |
|---|---|---|---|
| **Godot `RenderingDeviceGraph` `BufferUpdate` reordering** | **Critical** | Updating a shared UBO or dynamic VB between draws causes all draws in the frame to read the *last* written uniform/vertex data (corrupted UI transforms, wrong masking rects, flickering colors). | Two-Phase `FrameCommandBuffer`: bulk-upload the frame vertex arena once (binding byte offsets via `DrawListBindVertexBuffersFormat`) and map distinct uniform payloads to content-hashed pooled UBO RIDs updated at most once per flush in Phase 1 before any `DrawListBegin`. |
| **`VeldridShaderPart.WithPassthroughInput` fake color attachments** | **Critical** | `RenderPipelineCreate` fails on Godot `RenderingDevice` because injected `layout(location = 1..4) out` dummy fragment outputs set `fragment_output_mask != 0x1` on 1-attachment framebuffers. | Omit `WithPassthroughInput` in `GodotShaderPart`; emit clean `sh_Fragment_Output.h` with only `location = 0` (`o_Colour`). |
| **Godot `PluginLoadContext` (`LoadFromStream`) vs `RulesetStore` (`Assembly.LoadFrom`)** | **High** | `Assembly.GetEntryAssembly()` throws NRE in `RuntimeInfo`; `Assembly.Location` is `""`; `Assembly.LoadFrom` loads ruleset DLLs into `AssemblyLoadContext.Default` causing `IsSubclassOf(typeof(Ruleset))` to return `false` (0 rulesets available). | Guard `RuntimeInfo`, preload the 4 official rulesets into `PluginLoadContext` inside `OsuGodotBootstrap`, and load custom user rulesets via `AssemblyLoadContext.GetLoadContext(typeof(Ruleset).Assembly)!.LoadFromAssemblyPath(file)`. |
| **`GameThread.MakeCurrent()` overwriting `GodotSynchronizationContext`** | **High** | `InputThread` / `DrawThread` leave `GameThreadSynchronizationContext` installed on Godot's main thread after `_Process`, breaking Godot C# `Dispatcher` / `ToSignal` / `Callable` callbacks. | Save `SynchronizationContext.Current` before `PumpMainLoopStep()` in `GodotOsuHostNode._Process` and restore it unconditionally in `finally` alongside `ThreadSafety.ResetAllForCurrentThread()`. |
| **Main-thread blocking or `CanExit` teardown in `GameHost.Run()`** | **High** | Blocking `Window.Run()` freezes Godot; non-blocking `Window.Run()` with `CanExit == true` triggers `GameHost.Run()`'s `finally { performExit(true); }` on frame 0; `CanExit == false` hides desktop osu!'s Exit button. | Add `ExternalMainLoop => true` hook in `GameHost.cs` (~6 LOC) so `CanExit` remains `true` while deferring `performExit(true)` to `GodotOsuHostNode._ExitTree()`. |
| **Audio device contention between Godot `AudioServer` and `ManagedBass` (`BassWasapi`)** | **Medium** | Godot opens a default WASAPI/PipeWire/CoreAudio stream at boot, blocking `BassWasapi` exclusive mode or wasting an OS audio mixer thread. | Set `audio/driver/driver = "Dummy"` in `project.godot` so Godot allocates zero OS audio streams while `AudioThread` drives `ManagedBass` exclusively. |
| **Depth-stencil format variance across Vulkan GPUs (`D24UnormS8Uint` vs `D32SfloatS8Uint`)** | **Medium** | AMD RDNA GPUs on Vulkan often lack `VK_FORMAT_D24_UNORM_S8_UINT`, whereas some mobile/older GPUs prefer `D24UnormS8Uint`; hardcoding either fails `TextureCreate`. | Probe `rd.TextureIsFormatSupportedForUsage(..., DepthStencilAttachmentBit)` at `GodotRenderer.Initialise()` and select `D24UnormS8Uint` <-> `D32SfloatS8Uint` dynamically. |
| **FFmpeg `AVFrame->linesize` SIMD padding on non-aligned video widths** | **Medium** | Uploading `linesize[i] * height` bytes directly or reading `width * height` without row-stride stripping produces diagonal shearing or `TextureUpdate` byte-size mismatch errors on e.g. `854x480` beatmap videos. | Strip row padding (`linesize[i]` -> `planeWidth`) into a pooled staging array in `GodotVideoTexture` whenever `linesize[i] != planeWidth` before calling `rd.TextureUpdate`. |
| **Descriptor pool growth from uncached `UniformSetCreate`** | **Medium** | GodotSharp `UniformSetCreate` uses persistent pools (`p_linear_pool = false`); creating transient sets per draw leaks descriptors and crashes after minutes of gameplay. | Cache `UniformSet` RIDs by `(ShaderSetFormat, ResourceRids, SamplerRids)` with a reverse `ResourceRid -> UniformSetKey` index that calls `rd.FreeRid` immediately on texture/buffer disposal or FBO resize. |
