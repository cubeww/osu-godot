# osu-godot System Architecture

This document defines the end-to-end engineering architecture for converting **osu! (lazer)** (`ppy/osu`, `ppy/osu-framework`, `ppy/osu-resources`) into a **Godot 4.7+ (.NET 10)** project (`osu-godot`) by replacing `osu-framework`'s lower-level SDL2/SDL3 + Veldrid/OpenGL platform and rendering backends with a native **Godot 4.7 `DisplayServer` + Main `RenderingDevice`** backend layer while keeping the entire `osu.Game` / `osu.Framework` upper `Drawable` scene graph, rulesets, `ManagedBass` low-latency audio pipeline, and `Realm` database intact.

All design decisions in this specification are verified against the four reference codebases:
- **Godot Engine (`4.7.2-stable` Mono / `4.7.x`)**: `https://github.com/godotengine/godot` (`modules/mono/`, `servers/rendering/rendering_device*`)
- **osu! (lazer)**: `https://github.com/ppy/osu` (`net10.0`, `LangVersion 14.0`, ~4,974 `.cs` files)
- **osu!framework**: `https://github.com/ppy/osu-framework` (`net10.0`, `LangVersion 14.0`, ~1,536 `.cs` files)
- **osu!resources**: `https://github.com/ppy/osu-resources` (`ppy.osu.Game.Resources`, embedded shaders, skins, fonts, tracks, samples, textures)

---

## 1. Architectural Approach, Goals & Non-Goals

### 1.1 Why Framework Backend Replacement Beats a Native Godot Node Rewrite

Converting osu!lazer to Godot (.NET) admits three candidate paradigms. Evaluating them against the upstream codebases establishes a decisive winner:

| Candidate Strategy | Mechanism | Upstream Reuse | Fatal Bottlenecks / Why Selected or Rejected |
|---|---|---|---|
| **A. `osu-framework` Backend Layer on Godot (`osu.Framework.Godot`)** (**Selected**) | Implement `GodotGameHost : GameHost`, `GodotWindow : ISDLWindow`, and `GodotRenderer : Renderer` driving Godot's Main `RenderingDevice` + `Texture2Drd` and `DisplayServer`/`Input`, hosted by a thin `Godot.NET.Sdk` `Node`. | **~99.5%** of `osu`, **100%** of `osu-resources`, **~93%** of `osu-framework` | **Selected.** Preserves every `Drawable`, `[BackgroundDependencyLoader]` DI hierarchy, `Bindable<T>`, `TransformSequence`, rounded-rect SDF `MaskingInfo`, front-to-back depth pre-pass, offscreen `BufferedContainer` / slider `Path` `R16Sfloat` SDF rendering, all four rulesets (`osu!`, `taiko`, `catch`, `mania`), `Realm` schema v53+, SignalR multiplayer, `ManagedBass` sub-5 ms audio, and `OpenTabletDriver`. |
| **B. Hybrid `CanvasItem` / `SubViewport` Bridge** (**Rejected**) | Map `DrawNode` batches to Godot `RenderingServer.CanvasItemAddMesh` / `SubViewport`. | ~90% of `osu`, ~75% of `osu-framework` | **Rejected.** Godot's 2D `canvas_item` pipeline lacks depth and stencil attachments (breaking osu!'s `DrawOtherOpaqueInterior` front-to-back depth pre-pass, slider `Path` depth-tested SDF pre-pass, and stencil masking), supports only 6 fixed blend modes (no arbitrary `BlendingParameters` separate RGB/Alpha factors or `BlendingMask` color-channel write masks), fixes 2D vertex formats (incompatible with osu!'s 6-attribute `TexturedVertex2D` and `ParticleVertex2D`), and cannot execute mid-frame imperative `IFrameBuffer` ping-pong passes (`SubViewport` renders once per frame). |
| **C. Idiomatic Godot `Node` / `Control` / `.tscn` Rewrite** (**Rejected**) | Rewrite `Drawable` / `CompositeDrawable` (~3,800+ UI, skinning, storyboard, editor, and gameplay classes) into Godot `Control` / `Node2D` scenes, keeping only beatmap/PP math. | <20% of `osu`, 0% of `osu-framework` | **Rejected.** Forfeits `osu-framework`'s asynchronous BDL component streaming, sub-pixel relative-axes layout engine, pooled `DrawableHitObject` transforms, legacy/Argon/Triangles skinning engines, beatmap editor, and storyboard renderer — requiring a multi-year rewrite of ~500k+ LOC with severe behavioral drift and high per-object `GodotObject` native C++/C# marshaling overhead during 10,000-object beatmaps. |

### 1.2 Core Goals

1. **Zero-Compromise osu!lazer Parity inside Godot 4.7+ (.NET 10)**: Run `OsuGame` and all four official rulesets (`Osu`, `Taiko`, `Catch`, `Mania`) plus external user ruleset DLLs inside a standard Godot 4.7+ project (`project.godot`), buildable via `dotnet build` and runnable/exportable from the Godot Editor (`F5` / Export Templates).
2. **Eliminate SDL2/SDL3, Veldrid & Legacy OpenGL Runtime Dependencies**: Replace window management, display enumeration, OS cursor/IME/clipboard/drag-drop, input event harvesting, swapchain management, and GPU command submission with Godot 4.7's `DisplayServer`, `Window`, `Input`, `RenderingServer`, and low-level **`RenderingDevice`** (Vulkan, Direct3D 12, Metal) presented zero-copy via **`Texture2Drd`**.
3. **Unmodified osu! & osu!framework Shader Execution**: Compile upstream `.vs`/`.fs` shaders (both `osu.Framework/Resources/Shaders` and `osu.Game.Resources/Shaders`) directly to Vulkan SPIR-V via `VeldridShaderPart` + `ppy.Veldrid.SPIRV`, feeding Godot's `RDShaderSpirV` -> `RenderingDevice.ShaderCreateFromSpirV` / native binary shader container cache across Vulkan, D3D12 (SPIR-V -> DXIL), and Metal (SPIR-V -> MSL).
4. **Retain Rhythm-Critical Domain Native Libraries in `.NET 10`**: Preserve sub-5 ms audio latency, pitch/tempo DSP (`Nightcore`/`DoubleTime`/`HalfTime`), and hitsound concurrency by retaining **`ManagedBass`** (`bass`, `bass_fx`, `bassmix`, `basswasapi`) on a dedicated 1000 Hz `AudioThread`, alongside **`Realm`** (`realm-wrappers`) for beatmap/score persistence, **`FFmpeg.AutoGen`** for beatmap background video decoding into `GodotVideoTexture` YUV420P RD planes, **`OpenTabletDriver`** for raw USB HID tablet input, and **`ppy.managed-midi`** for MIDI input — while disabling Godot's built-in `AudioServer` (`audio/driver/driver = "Dummy"`) to prevent audio device contention.
5. **Strictly Bounded Upstream Patch Surface**: Require **zero** source edits to `osu.Game.Rulesets.*` and `osu.Game.Resources`, **zero** structural edits to `osu.Game` (replacing `osu.Desktop` with a thin ~150-LOC `OsuGameGodot : OsuGame` adapter), and at most **three surgical, <25-LOC total hooks** in `osu.Framework` (`InternalsVisibleTo`, hosted-CLR `RuntimeInfo` guards, and non-blocking `GameHost.ExternalMainLoop`).

### 1.3 Non-Goals

- **No `gl_compatibility` or `dummy` Godot renderer support**: Both return `null` from `RenderingServer.GetRenderingDevice()`. `osu-godot` targets Godot **Forward+** or **Mobile** (`RenderingDevice` over Vulkan, D3D12, or Metal).
- **No conversion of `Drawable`s into `Godot.Node`s**: Godot's `SceneTree` hosts a single lightweight root stage (`GodotOsuHostNode` + fullscreen `TextureRect` + optional debug overlay); osu!'s internal `Drawable` hierarchy remains pure managed C# with zero per-drawable C++ `GodotObject` allocations.
- **No Velopack self-updater**: Self-updating (`VelopackUpdateManager`) is replaced by `NoActionUpdateManager`; distribution uses Godot's export pipeline.
- **No WebAssembly (`web`) export in v1**: Godot 4.7 `.NET` and native `ManagedBass`/`Realm`/`FFmpeg` do not target browser Wasm; v1 targets desktop (`win-x64`, `linux-x64`, `osx-universal` / `arm64`), with Android/iOS documented as future phases.

---

## 2. High-Level Layered Architecture

```mermaid
flowchart TD
    subgraph L1["Layer 1: osu! Game & Rulesets (Microsoft.NET.Sdk, net10.0, Zero GodotSharp Ref)"]
        OsuGame["osu.Game (Beatmaps, Skinning, Screens, Online/SignalR, Storyboards, Editor)"]
        Rulesets["osu.Game.Rulesets.{Osu, Taiko, Catch, Mania} + User Ruleset DLLs"]
        OsuRes["osu.Game.Resources (Embedded Shaders, Fonts, Skins, Samples, Tracks, Textures)"]
    end

    subgraph L2["Layer 2: osu!framework Upper Engine (Microsoft.NET.Sdk, net10.0, Zero GodotSharp Ref)"]
        SceneGraph["Drawable / CompositeDrawable / Transforms / Layout / BDL SourceGen DI"]
        DrawNodes["TripleBuffer&lt;DrawNode&gt; / TextureAtlas / FontStore / ShaderManager"]
        RendererBase["osu.Framework.Graphics.Rendering.Renderer (State Stacks, Upload & Disposal Queues)"]
        DomainNative["AudioThread (ManagedBass + WASAPI) | VideoDecoder (FFmpeg) | OpenTabletDriver | Midi | Realm"]
    end

    subgraph L3["Layer 3: Godot Backend Layer — src/osu.Framework.Godot (Microsoft.NET.Sdk, net10.0 + GodotSharp)"]
        GodotHost["GodotGameHost : GameHost + GodotThreadRunner + GodotStorage"]
        GodotWin["GodotWindow : ISDLWindow + GodotClipboard + GodotBatteryInfo"]
        GodotRen["GodotRenderer : Renderer + FrameCommandBuffer (Two-Phase Upload & Replay)"]
        GodotGpu["GodotShader (Veldrid.SPIRV -> RDShaderSpirV) | PsoCache | UniformSetCache | GodotFrameBuffer | GodotTexture / GodotVideoTexture"]
    end

    subgraph L4["Layer 4: Thin Godot Host Project — hosts/osu.Godot (Godot.NET.Sdk 4.7.2+, net10.0)"]
        Bootstrap["OsuGodotBootstrap ([ModuleInitializer]: DllImportResolver, ALC Ruleset Preload, RuntimeInfo Init)"]
        HostNode["GodotOsuHostNode : Node (_Ready, _Input, _Process, _Notification, _ExitTree)"]
        GameAdapter["OsuGameGodot : OsuGame (Replaces OsuGameDesktop: IPC, StableStorage, DiscordRPC, BatteryInfo)"]
    end

    subgraph L5["Layer 5: Godot 4.7+ Engine Runtime (Single-Safe Render Thread, Audio Driver = Dummy)"]
        MainRD["Main RenderingDevice (Vulkan / D3D12 / Metal)"]
        Tex2Drd["Texture2Drd -> Fullscreen TextureRect (Zero-Copy Same-Frame Swapchain Composite)"]
        DisplayIn["DisplayServer / Window / Input / IME / Native FileDropped"]
    end

    Rulesets --> OsuGame
    OsuRes --> OsuGame
    OsuGame --> SceneGraph
    OsuGame --> DomainNative
    SceneGraph --> DrawNodes
    DrawNodes --> RendererBase

    GameAdapter --> OsuGame
    GameAdapter --> GodotHost
    HostNode --> GameAdapter
    HostNode --> GodotHost
    Bootstrap --> GodotHost

    GodotHost --> GodotWin
    GodotHost --> GodotRen
    GodotRen --> RendererBase
    GodotRen --> GodotGpu

    GodotGpu --> MainRD
    GodotRen --> Tex2Drd
    GodotWin --> DisplayIn
    HostNode --> DisplayIn
    HostNode --> Tex2Drd
```

---

## 3. Solution, SDK & `.NET 10` Hosting Topology

### 3.1 Verified `.NET 10` Compatibility with Godot 4.7.2 Mono

Upstream `osu` and `osu-framework` both require **`<TargetFramework>net10.0</TargetFramework>`** and **`<LangVersion>14.0</LangVersion>`** (`osu/Directory.Build.props`, `osu.Game/osu.Game.csproj`, `osu.Framework/osu.Framework.csproj`, using C# 14 features and `System.Threading.Lock`, `Microsoft.AspNetCore.SignalR.Client 10.0.13`, `System.Numerics.Tensors 10.0.11`).

Inspecting Godot 4.7.2's runtime configuration (`GodotSharp/Api/Release/GodotPlugins.runtimeconfig.json`) and MSBuild SDK (`modules/mono/editor/Godot.NET.Sdk/Godot.NET.Sdk/Sdk/Sdk.props` and `Sdk.targets`) confirms full native compatibility without downgrading `osu`:
- `GodotPlugins.runtimeconfig.json` specifies `"tfm": "net8.0"` with **`"rollForward": "LatestMajor"`**. When `godot.exe` initializes CoreCLR via `hostfxr`, it rolls forward directly onto the installed **`.NET 10.0` runtime (`Microsoft.NETCore.App 10.0.x`)**.
- `Godot.NET.Sdk` (`4.7.2`) imposes a *minimum* TFM of `net8.0` (`GodotMinimumRequiredTfm`) and accepts `<TargetFramework>net10.0</TargetFramework>` and `<LangVersion>14.0</LangVersion>` cleanly, referencing `net8.0` `GodotSharp.dll` inside the `.NET 10` compilation with zero binary or analyzer friction.

### 3.2 Strict SDK & Source-Generator Isolation Rule

**Critical Rule**: **Only `hosts/osu.Godot` may use `<Project Sdk="Godot.NET.Sdk/4.7.2">`.** Every other project (`osu.Framework`, `osu.Framework.Godot`, `osu.Game`, `osu.Game.Rulesets.*`, `osu.Game.Resources`) MUST use `<Project Sdk="Microsoft.NET.Sdk">`.

**Why this separation is mandatory**:
1. **Roslyn Source Generator Collision Prevention**:
   - `osu.Framework` and `osu.Game` rely heavily on `ppy.osu.Framework.SourceGeneration` (`DependencyInjectionSourceGenerator`, `HandleInputSourceGenerator`, `LongRunningLoadSourceGenerator`, `ConfigBindableSourceGenerator`), which requires `Drawable` subclasses to be `partial` and generates `osu.Framework.Allocation.ISourceGeneratedDependencyActivator` implementations.
   - `Godot.NET.Sdk` implicitly injects `Godot.SourceGenerators` (`Sdk.targets:33`), which scans every `partial` class in the compilation, redirects `BaseOutputPath` / `BaseIntermediateOutputPath` to `.godot/mono/temp/`, and defines `GODOT` / `TOOLS` preprocessor constants globally.
   - Keeping `Godot.NET.Sdk` confined to `hosts/osu.Godot` ensures `osu.Framework.SourceGeneration` runs solely on `osu.*` libraries while `Godot.SourceGenerators` runs solely on the 2–3 `Godot.Node` classes in `hosts/osu.Godot`.
2. **`osu.Framework.Godot` Decoupling**: `src/osu.Framework.Godot/osu.Framework.Godot.csproj` is a standard `Microsoft.NET.Sdk` (`net10.0`) class library referencing `<PackageReference Include="GodotSharp" Version="4.7.2" />` (resolved from a local `nuget.config` pointing to `GodotSharp/Tools/nupkgs` or NuGet.org) and `<ProjectReference>` to `osu.Framework`. It defines **zero** `Godot.Node` subclasses, so it never needs `Godot.SourceGenerators`.

### 3.3 Proposed Repository Layout

```text
osu-godot/
├── osu-godot.sln                        # Unified .NET 10 solution
├── .gitmodules                          # Pinned upstream Git submodules (osu, osu-framework, osu-resources)
├── nuget.config                         # Feeds: nuget.org + local GodotSharp/Tools/nupkgs (if offline)
├── Directory.Build.props                # Shared net10.0, LangVersion 14.0, Nullable, AllowUnsafeBlocks
├── README.md                            # Project overview & quickstart
├── docs/
│   ├── ARCHITECTURE.md                  # Complete technical architecture (this document)
│   └── ROADMAP.md                       # Phased milestones, verification criteria & risk register
├── patches/                             # Surgical upstream diffs (osu-framework.patch, osu.patch, osu-resources.patch)
├── scripts/                             # Submodule init & idempotent patch scripts (setup-submodules.ps1 / .sh)
├── src/
│   └── osu.Framework.Godot/             # Microsoft.NET.Sdk (net10.0) — Godot 4.7 backend for osu!framework
│       ├── osu.Framework.Godot.csproj
│       ├── Platform/                    # GodotGameHost, GodotThreadRunner, GodotWindow (: ISDLWindow),
│       │                                # GodotGraphicsSurface, GodotClipboard, GodotStorage, GodotNativeSleep
│       ├── Input/                       # GodotInputEventMapper (Godot Key/Mouse/Joy/Touch/IME -> osuTK/ISDLWindow),
│       │                                # GodotPenHandler (stylus pressure/tilt/inverted)
│       ├── Graphics/
│       │   ├── GodotRenderer.cs         # Subclasses osu.Framework.Graphics.Rendering.Renderer
│       │   ├── Commands/                # FrameCommandBuffer, RenderCommand stream, ArenaAllocator
│       │   ├── Buffers/                 # GodotVertexBatch<T>, GodotUniformBuffer<T>, GodotSSBO<T>, GodotFrameBuffer
│       │   ├── Pipelines/               # GodotPsoCache, GodotUniformSetCache, GodotVertexLayoutCache
│       │   ├── Shaders/                 # GodotShaderPart, GodotShader (Veldrid.SPIRV -> RDShaderSpirV + binary cache)
│       │   └── Textures/                # GodotNativeTexture, GodotVideoTexture (3-plane YUV420P), GodotMipmapGenerator
│       └── Native/                      # GodotNativeLibraryResolver (ManagedBass, FFmpeg, Realm, SQLitePCL)
├── hosts/
│   └── osu.Godot/                       # Godot.NET.Sdk (net10.0) — full osu!lazer Godot project
│       ├── project.godot                # Forward+, Single-Safe RD, audio/driver="Dummy", VSync/window defaults
│       ├── osu.Godot.csproj             # References osu.Framework.Godot, osu.Game, osu.Game.Rulesets.*, osu.Game.Resources
│       ├── Main.tscn                    # Root Control + fullscreen TextureRect (Texture2Drd) + GodotOsuHostNode
│       ├── OsuGodotBootstrap.cs         # [ModuleInitializer]: DllImportResolver, RuntimeInfo & ALC ruleset preload
│       ├── GodotOsuHostNode.cs          # Godot Node driving GodotGameHost lifecycle, _Input, _Process, _Notification
│       ├── OsuGameGodot.cs              # Replaces OsuGameDesktop (~150 LOC: IPC, StableStorage, Discord, BatteryInfo)
│       └── Packaging/                   # MSBuild target copying NativeLibs (bass*, avcodec*, e_sqlite3, realm-wrappers)
└── submodules/                          # Pinned upstream Git submodules + patches/*.patch
    ├── osu/                             # https://github.com/ppy/osu
    ├── osu-framework/                   # https://github.com/ppy/osu-framework (+ 3 surgical seam hooks)
    └── osu-resources/                   # https://github.com/ppy/osu-resources
```

### 3.4 Surgical Upstream Modification Footprint (`osu.Framework` & `osu.Game`)

Because `osu-godot` builds `osu.Framework`, `osu.Game`, `osu.Game.Rulesets.*`, and `osu.Game.Resources` from source, we audit every visibility and CLR-hosting assumption in upstream code. Exactly **three minimal seams** in `osu.Framework` (and one tiny optional constructor overload in `osu.Game`) are needed:

| # | File & Exact Line Reference | Upstream Issue under Godot 4.7 Mono | Surgical Modification (<25 LOC total) |
|---|---|---|---|
| **1** | `osu.Framework/Properties/AssemblyInfo.cs:12-18` | `IWindow.GraphicsSurface` (`IWindow.cs:24`), `ISDLWindow` (`ISDLWindow.cs:13`), `INativeTexture.FilteringMode`/`PixelFormat` (`INativeTexture.cs:20-25`), and `IRenderer` lifecycle hooks (`IRenderer.cs:56-192`) are `internal` / `protected internal` (exposed via `InternalsVisibleTo` to `osu.Framework.iOS` and `osu.Framework.Android`). | Add `[assembly: InternalsVisibleTo("osu.Framework.Godot")]` and `[assembly: InternalsVisibleTo("osu.Godot")]`. |
| **2** | `osu.Framework/RuntimeInfo.cs:18,23-40` | Under Godot's native C++ `hostfxr` launcher, `Assembly.GetEntryAssembly()` returns `null` (crashing `RuntimeInfo` static init on `.AsNonNull()` at line 39!), `PluginLoadContext` loads assemblies via `LoadFromStream` (`PluginLoadContext.cs:69`) so `Assembly.Location` is `""` (making `GetFrameworkAssemblyPath()` return `""`), and `AppContext.BaseDirectory` points to `GodotSharp/Api/<Config>/` instead of the project binary directory. | Change `StartupDirectory` to `{ get; internal set; } = AppContext.BaseDirectory;`, change line 39 to `(Assembly.GetEntryAssembly() ?? typeof(RuntimeInfo).Assembly)`, and fall back to `StartupDirectory` in `GetFrameworkAssemblyPath()` when `assembly.Location` is empty. |
| **3** | `osu.Framework/Platform/GameHost.cs:808,820-829` | In `GameHost.Run(Game)`, when `Window.Run()` returns immediately (non-blocking inside Godot `_Ready()`), `finally { if (CanExit) { performExit(true); host_running_mutex.Release(); } }` immediately kills all threads! Setting `CanExit => false` (like `IOSGameHost.cs:55`) hides the desktop Main Menu "Exit" button and disables `Host.Exit()`. | Add `protected virtual bool ExternalMainLoop => false;`. Change line 822 to `if (CanExit && (!ExternalMainLoop || ExecutionState != ExecutionState.Running))` and expose `protected void ShutdownExternalMainLoop()` to run `performExit(true); host_running_mutex.Release();` inside `GodotOsuHostNode._ExitTree()`. |
| **4** *(Optional)* | `osu.Game/IO/StableStorage.cs:21,24` | `StableStorage` constructor unnecessarily types its parameter as `DesktopGameHost` (`SDLGameHost` subclass) even though it only accesses `GameHost.GetStorage(string)`. | Widen constructor parameter `DesktopGameHost host` -> `GameHost host` so `OsuGameGodot.GetStorageForStableInstall()` supports osu!stable beatmap/skin migration natively. |

Additionally, in `osu.Framework.csproj`, `ppy.SDL2-CS`, `ppy.SDL3-CS`, and `ppy.Veldrid` runtime window/renderer usage is bypassed by `GodotGameHost` (preserving `ppy.Veldrid.SPIRV` solely for offline/load-time GLSL -> SPIR-V cross-compilation).

---

## 4. Godot `.NET` `PluginLoadContext`, Rulesets, Resources & Native DLLs

### 4.1 Godot `PluginLoadContext` Hazards & Mitigations

Inspecting Godot 4.7's C# bridge (`modules/mono/glue/GodotSharp/GodotPlugins/Main.cs` and `PluginLoadContext.cs`) reveals three runtime behaviors that break naïve .NET ports unless explicitly handled in `OsuGodotBootstrap`:

1. **`LoadFromStream` (`Assembly.Location == ""`)**:
   - `PluginLoadContext.Load` (`PluginLoadContext.cs:60-70`) opens every project `.dll` as a `FileStream` and calls `LoadFromStream(assemblyFile)` so Windows does not file-lock DLLs while the Godot Editor rebuilds C#.
   - Consequently, `typeof(OsuGameBase).Assembly.Location` is `""`.
   - *Verified behavior*: `OsuGameBase.load()` (`OsuGameBase.cs:272-282`) already wraps `File.OpenRead(typeof(OsuGameBase).Assembly.Location)` in a `try/catch` (originally for Android APK in-memory loading) and falls back cleanly to `$"{Version}-{RuntimeInfo.OS}".ComputeMD5Hash()`.
   - *Fix in `OsuGodotBootstrap`*: Resolve the true assembly output directory via `ProjectSettings.GlobalizePath("res://.godot/mono/temp/bin/" + config)` in editor runs or `Path.GetDirectoryName(OS.GetExecutablePath())` / `data_<AppName>_windows_x86_64` in exported builds, and assign `RuntimeInfo.StartupDirectory` and `RuntimeInfo.EntryAssembly = typeof(OsuGameGodot).Assembly` before instantiating `GodotGameHost`.

2. **Ruleset Discovery Across `AssemblyLoadContext` Boundaries (`RulesetStore.cs:88-169`)**:
   - `osu.Game` discovers `osu!`, `taiko`, `catch`, `mania`, and custom rulesets in `RulesetStore`:
     1. `loadFromAppDomain()` scans `AppDomain.CurrentDomain.GetAssemblies()` for `osu.Game.Rulesets.*`.
     2. `loadFromDisk()` scans `RuntimeInfo.StartupDirectory` and calls **`Assembly.LoadFrom(file)`** (`RulesetStore.cs:140`).
     3. `loadUserRulesets()` scans `<user-storage>/rulesets/osu.Game.Rulesets.*.dll` and calls **`Assembly.LoadFrom(file)`**.
   - **The ALC Bug**: `osu.Game.dll` lives inside Godot's **`PluginLoadContext`**, whereas `Assembly.LoadFrom(file)` loads into **`AssemblyLoadContext.Default`**! If a ruleset DLL is loaded via `Assembly.LoadFrom`, either `Default` ALC fails to find `osu.Game`, or it loads a *second* copy of `osu.Game.dll` into `Default` ALC — causing `t.IsSubclassOf(typeof(Ruleset))` (`RulesetStore.cs:164`) to return **`false`** across the two ALCs! Furthermore, referencing `osu.Game.Rulesets.*.csproj` in `osu.Godot.csproj` does not populate `AppDomain.CurrentDomain.GetAssemblies()` until a type from each assembly is referenced.
   - **Solution**:
     - **Official Rulesets**: `OsuGodotBootstrap.Initialize()` explicitly touches `typeof(OsuRuleset)`, `typeof(TaikoRuleset)`, `typeof(CatchRuleset)`, and `typeof(ManiaRuleset)`, forcing `PluginLoadContext` to load all four into the exact same ALC before `OsuGameBase` constructs `RealmRulesetStore`. `loadFromAppDomain()` immediately registers all four, and `LoadedAssemblies.Any(a => a.Key.FullName == assembly.FullName)` (`RulesetStore.cs:159`) skips redundant disk loads.
     - **Custom User Rulesets (`storage/rulesets/*.dll`)**: Register a `PluginLoadContext.Resolving` / `AssemblyLoadContext.Default.Resolving` handler (and/or swap `Assembly.LoadFrom(file)` in `RulesetStore.cs:140` to `(AssemblyLoadContext.GetLoadContext(typeof(Ruleset).Assembly) ?? AssemblyLoadContext.Default).LoadFromAssemblyPath(file)`), guaranteeing third-party rulesets bind against the active `PluginLoadContext` `osu.Game` types.

3. **Collectible Editor ALC Teardown**:
   - When running the game (`F5` / exported binary), Godot launches a child process with `_editorHint = false` (`isCollectible = false`), so static state behaves identically to standalone `.NET 10`. No `[Tool]` attribute is ever placed on `GodotOsuHostNode`, ensuring `osu.Framework` threads, `Realm`, and `ManagedBass` never spin up inside the Godot Editor process itself.

### 4.2 `osu-resources` & `osu.Framework` Embedded Resource Stores

Both `Game.load()` (`osu.Framework/Game.cs:175`, `new DllResourceStore(typeof(Game).Assembly)`) and `OsuGameBase.load()` (`osu.Game/OsuGameBase.cs:284`, `new DllResourceStore(OsuResources.ResourceAssembly)`) pass an in-memory `Assembly` reference to `DllResourceStore(Assembly)` (`DllResourceStore.cs:38-42`), which reads assets via `Assembly.GetManifestResourceStream(...)`. Because PE manifest resources remain intact when `PluginLoadContext` calls `LoadFromStream`, **100% of `osu-resources` (`Beatmaps`, `Fonts`, `Samples`, `Skins`, `Shaders`, `Textures`, `Tracks`) and `osu.Framework/Resources` load unmodified with zero asset extraction or Godot `.import` duplication**.

### 4.3 Native Library Packaging & `DllImportResolver` Architecture

Per project requirements, domain native libraries (`ManagedBass`, `Realm`, `FFmpeg.AutoGen`, `SQLitePCLRaw`, `OpenTabletDriver`) are retained inside the Godot `.NET 10` process while `SDL2`, `SDL3`, and `Veldrid` native libraries are dropped:

| Subsystem | Managed Package(s) | Native Binaries (`win-x64` / `linux-x64` / `osx`) | Godot Integration & Resolution Strategy |
|---|---|---|---|
| **Low-Latency Audio & DSP** | `ppy.ManagedBass`, `.Fx`, `.Mix`, `.Wasapi` | `bass.dll`, `bass_fx.dll`, `bassmix.dll`, `basswasapi.dll` (`.so` / `.dylib`) | Resolved via `GodotNativeLibraryResolver`. Linux preloads `libbass.so` with `RTLD_LAZY \| RTLD_GLOBAL` before `libbass_fx.so` (`AudioThread.cs:179-183`). Godot `project.godot` sets `audio/driver/driver = "Dummy"` so Godot opens zero OS audio handles. |
| **Beatmap / Score Database** | `Realm 20.1.0`, `SQLitePCLRaw.bundle_e_sqlite3` | `realm-wrappers.dll`, `e_sqlite3.dll` (`.so` / `.dylib`) | Resolved via `GodotNativeLibraryResolver`; `RealmAccess` runs schema v53+ migrations and reactive notifications on `UpdateThread.SynchronizationContext`. |
| **Background Video Decoding** | `FFmpeg.AutoGen 4.3.0.1` | `avutil-56`, `avcodec-58`, `avformat-58`, `swscale-5` | `FFmpeg.AutoGen.ffmpeg.RootPath` is explicitly set in `OsuGodotBootstrap` to the resolved native binary folder (`<output>/runtimes/<rid>/native/` or flat export dir); Linux preloads in dependency order (`avutil` -> `avcodec` -> `avformat` -> `swscale`) with `RTLD_GLOBAL` (`VideoDecoder.cs:114-128`). |
| **SPIR-V Shader Compiler** | `ppy.Veldrid.SPIRV 1.0.15` | `libveldrid-spirv` (`veldrid-spirv.dll` / `.so` / `.dylib`) | Used strictly as an in-memory `shaderc` + `SPIRV-Cross` reflection compiler (`SpirvCompilation.CompileGlslToSpirv`); touches zero GPU/window handles. |
| **Tablet & MIDI Input** | `OpenTabletDriver 0.6.8.1`, `ppy.managed-midi` | OS HID / WinMM / ALSA / CoreMIDI system APIs | Pure OS HID/MIDI bindings; work unmodified with `GodotWindow`. |

**MSBuild & Export Deployment (`hosts/osu.Godot/osu.Godot.csproj`)**:
- Because `Godot.NET.Sdk` sets `<AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>` and outputs to `.godot/mono/temp/bin/$(Configuration)/`, an MSBuild `AfterTargets="Build;Publish"` target copies `runtimes/$(RuntimeIdentifier)/native/*` from `ppy.osu.Framework.NativeLibs`, `Realm`, `SQLitePCLRaw`, and `ppy.Veldrid.SPIRV` into `.godot/mono/temp/bin/$(Configuration)/native/` (for `F5` editor runs) and registers an `EditorExportPlugin._ExportBegin` script (or publish hook) to bundle those native binaries alongside `data_osu.Godot_<platform>/` on export.
- `OsuGodotBootstrap` registers `NativeLibrary.SetDllImportResolver` on each target assembly during `[ModuleInitializer]` startup, probing `native/` and the executable directory deterministically.

---

## 5. Lifecycle Inversion, Dual Threading Model & SynchronizationContext

### 5.1 Non-Blocking `GameHost` Lifecycle Inversion

In desktop `osu!`, `Program.Main()` calls blocking `host.Run(new OsuGameDesktop(args))`, which spins inside `SDLWindow.Run()` until exit. Inside Godot, replacing `SceneTree` with a custom `MainLoop` would forfeit `Window`, `TextureRect`, `Texture2Drd` viewport compositing, and Godot input dispatch. Instead, **`GodotOsuHostNode : Node`** drives **`GodotGameHost`** non-blockingly across Godot's `Node` callbacks:

```mermaid
sequenceDiagram
    participant Engine as Godot Main::iteration()
    participant Boot as OsuGodotBootstrap
    participant Node as GodotOsuHostNode (Node)
    participant Host as GodotGameHost : GameHost
    participant Runner as GodotThreadRunner (Audio + Update Threads)
    participant Ren as GodotRenderer (Main RD)
    participant RS as RenderingServer / Swapchain

    Boot->>Boot: [ModuleInitializer] SetDllImportResolver, RuntimeInfo, Preload 4 Ruleset Assemblies
    Engine->>Node: _Ready()
    Node->>Node: Verify Main RenderingDevice != null, Configure fullscreen TextureRect + Texture2Drd
    Node->>Host: Check NamedPipe IPC (forward .osz/.osk/osu:// args & Quit if secondary instance)
    Node->>Host: host.Run(new OsuGameGodot(args)) [ExternalMainLoop = true]
    Host->>Ren: SetupRendererAndWindow(GodotRenderer, GodotWindow)
    Host->>Runner: Start() (Spawns 1000 Hz AudioThread + 1000 Hz UpdateThread; pins Input & Draw to Main Thread)
    Host->>Host: bootstrapSceneGraph(game) & return immediately from Window.Run()

    loop Every Godot Frame
        Engine->>Node: _Input(InputEvent) / _Notification(WM_*)
        Node->>Host: GodotWindow queues osuTK Input & IME events (thread-safe ring)
        Engine->>Node: _Process(double delta)
        Node->>Node: Save GodotSynchronizationContext
        Node->>Runner: GodotWindow.PumpFrame() -> RunMainLoop()
        Runner->>Host: 1. InputThread.RunSingleFrame() (harvests queued inputs -> UserInputManager)
        Note over Runner: (Concurrent 1000 Hz AudioThread & UpdateThread publish TripleBuffer<DrawNode>)
        Runner->>Host: 2. DrawThread.RunSingleFrame() -> DrawFrame()
        Host->>Ren: BeginFrame -> DrawOtherOpaqueInterior -> DrawOther -> FinishFrame()
        Ren->>MainRD: RenderingServer.CallOnRenderThread(FlushFrameCommandBuffer)
        Note over MainRD: Phase 1: Texture uploads/copies + Bulk BufferUpdate (VB, SSBO, Pooled UBOs)
        Note over MainRD: Phase 2: DrawList passes -> Offscreen FrameBuffers & Faux Backbuffer (Texture2Drd)
        Node->>Node: Restore GodotSynchronizationContext
        Engine->>RS: RenderingServer::sync() & draw_viewports()
        RS->>RS: Composite fullscreen TextureRect (sampling already-rendered Texture2Drd)
        Engine->>MainRD: swap_buffers() -> _begin_frame(true)
    end

    Engine->>Node: _Notification(WM_CLOSE_REQUEST) or OsuGame.Exit()
    Node->>Host: RequestExit() -> SceneTree.Quit()
    Engine->>Node: _ExitTree()
    Node->>Host: ShutdownExternalMainLoop() (Stops Update->Audio threads, frees all RD RIDs & Realm/BASS)
```

### 5.2 Render Thread Model & Zero-Latency Same-Frame Presentation

- **Required `project.godot` Configuration**:
  - `rendering/renderer/rendering_method = "forward_plus"` (or `"mobile"`)
  - `rendering/driver/threads/thread_model = 1` (**`Single-Safe`**, `OS::RENDER_THREAD_SAFE`, Godot's default)
  - `audio/driver/driver = "Dummy"`
- **Why `Single-Safe` Eliminates 1-Frame Presentation Lag**:
  In Godot 4.7's `Main::iteration()` (`main/main.cpp:5062-5097`), `MainLoop::process()` (`GodotOsuHostNode._Process`) executes **before** `RenderingServer::sync()` and `RenderingServer::draw()`. Under `Single-Safe`, the main thread *is* the render thread, so `RenderingServer.CallOnRenderThread(flushCallable)` inside `GodotRenderer.FinishFrame()` executes **synchronously** during `_Process`, writing all osu! geometry into the `Texture2Drd` color attachment RID. Moments later in the *same* `Main::iteration()`, `RendererViewport::draw_viewports()` samples `Texture2Drd` via the fullscreen `TextureRect` and presents it directly to the OS swapchain — achieving **zero extra frame of display latency** (critical for rhythm gameplay).

### 5.3 Hybrid `GodotThreadRunner`: Preserving 1000 Hz osu! Input/Update Precision

A unique requirement of **osu!** compared to standard 60 FPS games is sub-frame judgement and audio timing: in `MultiThreaded` mode (`FrameworkSetting.ExecutionMode`), osu! runs `UpdateThread` at up to **1000 Hz** (`2x` / `4x` / `8x` refresh rate or `1000 Hz` cap, `GameHost.cs:1329-1391`) and `AudioThread` on a dedicated thread, communicating with `DrawThread` via a lock-free `TripleBuffer<DrawNode>` (`GameHost.cs:458,486,522`).

Meanwhile, Godot's Main `RenderingDevice` enforces `ERR_RENDER_THREAD_GUARD` — all `RenderingDevice` commands must execute on Godot's main/render thread, and `DrawFrame()` must never block Godot's main thread waiting for `UpdateThread`.

`GodotThreadRunner : ThreadRunner` supports **both** `ExecutionMode` options seamlessly:

1. **`ExecutionMode.SingleThread`**:
   - All four conceptual `GameThread`s (`InputThread`, `AudioThread`, `UpdateThread`, `DrawThread`) execute sequentially on Godot's main thread inside `_Process(delta)` with `Clock.Throttling = false`, paced directly by Godot's VSync or `Engine.MaxFps`.
2. **`ExecutionMode.MultiThreaded` (Default Desktop Competitive Mode)**:
   - **`AudioThread`**: Runs on its own dedicated background OS thread at `1000 Hz` (`ManagedBass` + `BassWasapi`). Zero Godot API interaction.
   - **`UpdateThread`**: Runs on its own dedicated background OS thread at `MaximumUpdateHz` (up to `1000 Hz`), advancing `GameplayClock`, hit-object judgements, transforms, async BDL load continuations, and **`RealmAccess`** (`updateThread.SynchronizationContext`), publishing completed `DrawNode` trees into `TripleBuffer<DrawNode> drawRoots`. Zero Godot API interaction.
   - **`InputThread` + `DrawThread` (Pinned to Godot Main Thread)**: Initialized via `Initialize(withThrottling: false)` without spawning a conflicting background `DrawThread` OS thread. On each Godot `_Process(delta)`:
     1. `InputThread.RunSingleFrame()` flushes events captured during `_Input` into osu!'s thread-safe input queue for immediate consumption by the 1000 Hz `UpdateThread`.
     2. `DrawThread.RunSingleFrame()` calls `GodotGameHost.DrawFrame()`, acquiring the newest `DrawNode` snapshot via `drawRoots.GetForRead(timeout: 0)` (non-blocking; if `UpdateThread` has not produced a new snapshot since the last display refresh, the `TextureRect` retains the existing `Texture2Drd` frame at zero GPU cost; during startup before the first `DrawNode` arrives, `Texture2Drd` displays its initial black clear).
   - **Frame Pacing Mapping (`FrameworkSetting.FrameSync`)**:
     - `FrameSync.VSync` / `VSyncVRR` -> `DisplayServer.WindowSetVsyncMode(VsyncMode.Enabled)` (or `Adaptive`), `Engine.MaxFps = 0` (`VSyncVRR` caps `Engine.MaxFps = (int)Math.Floor(refreshRate * 0.985)` matching `GameHost.cs:1358`).
     - `FrameSync.Limit2x` / `Limit4x` / `Limit8x` -> `DisplayServer.WindowSetVsyncMode(VsyncMode.Disabled)`, `Engine.MaxFps = Math.Min(1000, (int)(refreshRate * multiplier))`.
     - `FrameSync.Unlimited` -> `DisplayServer.WindowSetVsyncMode(VsyncMode.Disabled)`, `Engine.MaxFps = AllowBenchmarkUnlimitedFrames ? 0 : 1000`.
   - **Off-Thread GPU Creation & Disposal Safety**: Upstream `osu.Framework.Graphics.Rendering.Renderer` already marshals all off-thread BDL loader actions (`Texture.SetData` -> `textureUploadQueue`, `Shader` GPU creation -> `ScheduleExpensiveOperation`, finalizer/dispose cleanup -> `ScheduleDisposal` / `disposalQueue`) onto `Renderer.BeginFrame()` (`Renderer.cs:204-298`), which executes exclusively on `DrawThread` (== Godot's main/render thread).

### 5.4 Main-Thread `SynchronizationContext` Preservation

`GameThread.MakeCurrent()` (`GameThread.cs:286-291`) unconditionally executes:
```csharp
ThreadSafety.ResetAllForCurrentThread();
SynchronizationContext.SetSynchronizationContext(synchronizationContext);
```
If left unguarded inside `GodotOsuHostNode._Process`, `InputThread` and `DrawThread` overwrite Godot's `GodotSynchronizationContext` (`Dispatcher.SynchronizationContext`) on the main OS thread, breaking Godot C# `Callable` / `ToSignal` continuations. `GodotOsuHostNode._Process` therefore brackets every frame pump with:
```csharp
var godotSyncCtx = SynchronizationContext.Current;
try
{
    godotWindow.PumpMainLoopStep();
}
finally
{
    ThreadSafety.ResetAllForCurrentThread();
    SynchronizationContext.SetSynchronizationContext(godotSyncCtx);
}
```
Meanwhile, on the dedicated background `UpdateThread`, `UpdateThread.SynchronizationContext` (`GameThreadSynchronizationContext`) remains permanently active and drains `synchronizationContext.RunWork()` every tick (`GameThread.cs:454`), satisfying `RealmAccess` (`RealmAccess.cs:211`) reactive change-set notifications without modification.

---

## 6. Graphics Backend (`GodotRenderer : Renderer` & Main `RenderingDevice`)

### 6.1 Subclassing `osu.Framework.Graphics.Rendering.Renderer`

Rather than re-implementing `IRenderer`'s 50+ high-level methods from scratch, `GodotRenderer` inherits directly from **`osu.Framework.Graphics.Rendering.Renderer`** (`Renderer.cs:36`), mirroring `VeldridRenderer` and `DeferredRenderer`. This gives `GodotRenderer` 100% upstream parity for:
- All 10 state stacks (`viewportStack`, `projectionMatrixStack`, `maskingStack`, `scissorRectStack`, `scissorOffsetStack`, `scissorStateStack`, `depthStack`, `stencilStack`, `frameBufferStack`, `shaderStack`).
- `GlobalUniformData` dirty tracking and packing (`g_GlobalUniforms` at `set = 0, binding = 0`).
- Front-to-back `BackbufferDepth` assignment (`DepthValue`), `TextureAtlas` packing (`WHITE_PIXEL` fallback), `MaxTexturesUploadedPerFrame` throttling, `expensiveOperationQueue`, and 4-frame delayed `RendererDisposalQueue`.

### 6.2 Coordinate Space, Clip Space, Depth & Winding Proof

All three Godot 4.7 `RenderingDevice` drivers standardize on **Vulkan NDC conventions**:
- Clip-space `X` in `[-1, +1]` (left to right), **`Y` in `[-1, +1]` (`-1` = top, `+1` = bottom)**, and **`Z` in `[0, 1]`**:
  - **Vulkan** (`rendering_device_driver_vulkan.cpp:5669-5681`): positive-height viewport `(x, y, +w, +h)`, `Z in [0, 1]`.
  - **Direct3D 12** (`rendering_shader_container_d3d12.cpp:377-379`): Godot's SPIR-V -> DXIL container compiler sets `DXIL_SPIRV_Y_FLIP_UNCONDITIONAL`, flipping `+Y`-down SPIR-V back to D3D12 `+Y`-up before D3D12's `1 - y` viewport transform.
  - **Metal** (`rendering_shader_container_metal.cpp:415`): Godot's SPIRV-Cross MSL container compiler sets `options.vertex.flip_vert_y = true`, flipping `+Y`-down SPIR-V back to Metal `+Y`-up before Metal's `1 - y` viewport transform.
- All RD textures (both `GodotFrameBuffer` targets and the `Texture2Drd` faux backbuffer sampled by `renderer_canvas_render_rd.cpp`) place **UV `(0, 0)` at the top-left texel**.

`GodotRenderer` reports:
```csharp
public override bool IsDepthRangeZeroToOne => true;
public override bool IsUvOriginTopLeft => true;
public override bool IsClipSpaceYInverted => true;
```

Tracing `osu.Framework`'s built-in projection matrix (`Renderer.PushViewport` -> orthographic top-left `(0, 0)` to `(-1, +1)` OpenGL clip space) through `Internal/sh_Vertex_Output.h` (`lines 10-20`):
1. User vertex shader computes `gl_Position = g_ProjMatrix * vec4(m_Position, 1.0, 1.0)` (putting screen top `y = 0` at `+1` and `z` in `[-1, 1]`; or `gl_Position.z = m_BackbufferDrawDepth` when `g_BackbufferDraw` is true).
2. `sh_Vertex_Output.h` executes:
   - `if (g_IsDepthRangeZeroToOne) gl_Position.z = gl_Position.z / 2.0 + 0.5;` -> maps `[-1, 1]` monotonically into `[0, 1]` (matching `DepthValue` precision in `DepthValue.cs`, which already inspects `IsDepthRangeZeroToOne`).
   - `bool requiresFramebufferInvert = !g_BackbufferDraw && !g_IsUvOriginTopLeft;` -> evaluates to **`false`** everywhere because `g_IsUvOriginTopLeft == true`!
   - `if (g_IsClipSpaceYInverted || requiresFramebufferInvert) gl_Position.y = -gl_Position.y;` -> negates `+1` (top) to **`-1` (top)** for both the faux backbuffer and every offscreen `GodotFrameBuffer`!
3. Rasterizer culling: Matching `GraphicsPipeline.cs:30` (`RasterizerStateDescription.CULL_NONE`), `GodotRenderer` configures `RDPipelineRasterizationState { CullMode = RenderingDevice.PolygonCullMode.Disabled }`, so arbitrary UI/slider/storyboard triangle winding never culls.

**Result**: Zero custom SPIR-V Y-flip patching, zero RT-vs-backbuffer UV flipping, and 1:1 visual parity across Vulkan, D3D12, and Metal.

### 6.3 Faux Backbuffer & `Texture2Drd` Presentation

- `GodotRenderer` manages a **Faux Backbuffer** sized to `Window.ClientSize` (clamped `>= 1x1`):
  - **Color Attachment**: `DataFormat.R8G8B8A8Unorm`, usage `SamplingBit | ColorAttachmentBit | CanCopyFromBit | CanCopyToBit`. (`CanCopyFromBit` enables `TakeScreenshot()` via `rd.TextureGetData(colorRid, 0)` -> `Image<Rgba32>.LoadPixelData<Rgba32>(bytes, w, h)`).
  - **Depth-Stencil Attachment**: Probed at startup via `rd.TextureIsFormatSupportedForUsage(DataFormat.D24UnormS8Uint, DepthStencilAttachmentBit)` with automatic fallback to `DataFormat.D32SfloatS8Uint` (guaranteeing compatibility across NVIDIA, AMD, Intel, and Apple Silicon GPUs for both osu!'s front-to-back depth pre-pass and 8-bit stencil operations).
  - **Framebuffer RID**: Created via `rd.FramebufferCreate([colorRid, depthStencilRid])`.
- Presentation: `colorRid` is bound to `Godot.Texture2Drd.TextureRdRid` on a fullscreen `TextureRect` (`AnchorsPreset = FullRect`, `ExpandMode = IgnoreSize`, `StretchMode = Scale`). On window resize during `BeginFrame(windowSize)`, the old backbuffer `Framebuffer` + attachments (and any cached `UniformSet`s referencing them) are freed after reassigning `Texture2Drd.TextureRdRid` to the newly allocated color RID.

### 6.4 Two-Phase `FrameCommandBuffer` (Solving Godot `RenderingDeviceGraph` Constraints)

Godot 4.7's `RenderingDevice` and `RenderingDeviceGraph` enforce two strict low-level rules (`servers/rendering/rendering_device.h:224-266`):
1. **`BufferUpdate` and `TextureUpdate` / `TextureCopy` cannot be called while a `DrawList` is open.**
2. **`RenderingDeviceGraph` reorders all `BufferUpdate` commands on a given buffer `RID` to execute *before* all draw calls in the command buffer that read that `RID`** — meaning `BufferUpdate(uboA, val1) -> Draw1 -> BufferUpdate(uboA, val2) -> Draw2` causes `Draw1` to read `val2`! Furthermore, GodotSharp C#'s `DrawListBindUniformSet(drawList, uniformSet, index)` does **not** expose `VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC` dynamic byte offsets.

Inspired directly by `osu-framework`'s own `DeferredRenderer` / `EventProcessor` (`osu.Framework/Graphics/Rendering/Deferred/EventProcessor.cs:87-229`), `GodotRenderer` records all frame activity into a zero-allocation **`FrameCommandBuffer`** and flushes in **two strict phases** inside `FinishFrame()` (`RenderingServer.CallOnRenderThread`):

```mermaid
flowchart LR
    subgraph Record["DrawFrame() Recording (Managed Arenas)"]
        VBWrite["GodotVertexBatch&lt;T&gt;.Draw() -> Append bytes to FrameVertexArena"]
        UBOWrite["GodotUniformBuffer&lt;T&gt;.Data= -> Hash & snapshot bytes into FrameUniformArena"]
        SSBOWrite["GodotSSBO&lt;T&gt;[i]= -> Stage dirty span"]
        CmdStream["State / FrameBuffer / Clear / Viewport / Scissor / DrawIndexed commands"]
    end

    subgraph Phase1["Flush Phase 1: Pre-Pass Uploads (No DrawList Open)"]
        TexUp["1. Dequeued TextureUpdate / Sub-Rect Staging TextureCopy / YUV420P Planes / Mipmap Downsample Passes"]
        VBOUp["2. 1 Bulk rd.BufferUpdate(dynamicVbRid, 0, totalVbBytes)"]
        SSBOUp["3. rd.BufferUpdate on dirty StorageBuffer RIDs (versioned on mid-frame re-mutation)"]
        UBOUp["4. Deduplicated Content-Hashed Pooled UBO RIDs:<=1 rd.BufferUpdate per UBO RID per flush"]
    end

    subgraph Phase2["Flush Phase 2: Render Pass & DrawList Replay"]
        LazyPass["Lazy DrawListBegin(fbRid, load/clear flags, clearColor, clearDepth, clearStencil, viewportRect)"]
        Bind["Bind RenderPipeline (PSO Cache) + Scissor + UniformSets (Set 0..K) + VertexBuffersFormat(byteOffset) + IndexArray"]
        Draw["rd.DrawListDraw(drawList, useIndices: true, instances: 1)"]
    end

    Record --> Phase1 --> Phase2
```

#### Key Mechanics of Phase 1 & Phase 2:
1. **Dynamic Vertex Arena + `DrawListBindVertexBuffersFormat`**:
   - All `GodotVertexBatch<TVertex>` flushes copy their vertices (aligned to `sizeof(TVertex)`) into a frame-scoped managed byte arena backed by a growing GPU `VertexBuffer` RID (`rd.BufferCreate`).
   - Phase 1 performs **one bulk `rd.BufferUpdate(vbRid, 0, usedBytes, span)`** for the entire frame.
   - Phase 2 binds per-draw byte offsets directly via Godot 4.7's **`rd.DrawListBindVertexBuffersFormat(drawList, vertexFormatId, vertexCount, [vbRid], [byteOffset])`** (`rendering_device.cpp:9158`), eliminating thousands of per-batch `VertexArrayCreate` RID allocations!
2. **Static Shared Quad & Linear `Uint16` Index Buffers**:
   - `osu-framework` caps vertex batches at `IRenderer.MAX_VERTICES = 65535` (`MAX_QUADS = 10922`, `INDICES_PER_QUAD = 6`: `[0, 1, 2, 2, 3, 0]`).
   - `GodotRenderer` pre-allocates one static `Uint16` Quad `IndexBuffer` (`10,922 * 6` indices) and one static `Uint16` Linear `IndexBuffer` (`0..65534`), caching `rd.IndexArrayCreate(ibRid, indexOffsetElements, indexCount)` slices by `(layout, indexOffset, indexCount)` (`indexOffset` is in **elements**, `rendering_device.cpp:4088-4103`).
3. **Content-Hashed Pooled `UniformBuffer`s (Zero Dynamic-Offset Requirement, Zero RDG Corruption)**:
   - Whenever `GlobalUniformData` (`g_GlobalUniforms`, 208 bytes `std140`) or any user `IUniformBuffer<TData>` (`Masking`, `BlurParameters`, `PathTextureParameters`, `ArgonBarPathParameters`, `CursorTrailParameters`, etc.) is bound for a draw, `FrameCommandBuffer` computes a fast 64-bit `XxHash3` / `FNV-1a` over `(blockSize, bytes)`.
   - Identical uniform payloads within the same frame (e.g., returning to parent `g_GlobalUniforms` after popping `MaskingInfo`) reuse the **same** pooled `UniformBuffer` RID with zero duplicate upload!
   - Distinct uniform payloads lease separate `UniformBuffer` RIDs from size-bucketed pools (`64 B`, `256 B`, `512 B`, `1 KB`, `4 KB`, `16 KB`, `64 KB`), each updated **once** in Phase 1 via `rd.BufferUpdate(uboRid, 0, alignedSize, span)` before any `DrawListBegin`.
4. **`GodotShaderStorageBufferObject<TData>` (`IShaderStorageBufferObject<TData>`)**:
   - `GodotRenderer` supports native Vulkan/D3D12/Metal storage buffers (`UseStructuredBuffers => true`, backed by `rd.StorageBufferCreate` and bound as `RDUniformType.StorageBuffer`). If an SSBO is mutated multiple times across different draws in the same frame, `FrameCommandBuffer` snapshots a versioned `StorageBuffer` RID from the pool so RDG reordering never overwrites an earlier draw's buffer contents.
5. **Lazy `DrawList` Lifecycle, `Viewport` Changes & Clamped Dynamic Scissor**:
   - `SetFrameBuffer` and `Clear(ClearInfo)` update pending target/clear state without immediately opening a `DrawList`. When the first draw (or standalone `Clear` before target unbind) executes:
     - Pending clear -> `DrawFlags.ClearColor0 | DrawFlags.ClearDepth | DrawFlags.ClearStencil` (masked to attachments present on the target).
     - No pending clear (e.g., resuming a `BufferedContainer` or backbuffer after an offscreen slider `Path` pass!) -> **`DrawFlags.DefaultAll` (`0`)**, preserving existing color, depth, and stencil contents.
   - Because GodotSharp C# does not expose mid-pass `DrawListSetViewport` (`viewport` comes from `DrawListBegin`'s `region` parameter), changing `Viewport` while a `DrawList` is open cleanly closes `DrawListEnd()` and reopens `DrawListBegin(..., DrawFlags.DefaultAll, newViewportRect)` on the same framebuffer.
   - `Scissor`: When `ScissorState == true`, `Scissor` is intersected with the active `Viewport` and framebuffer bounds (`width >= 0, height >= 0`) and applied via `rd.DrawListEnableScissor(drawList, clampedRect)`; when `false`, `rd.DrawListDisableScissor(drawList)`.
   - **Read/Write Hazard Guard**: Opening a `DrawList` on a `GodotFrameBuffer` verifies that its color `Texture` is not simultaneously bound in an active `UniformSet` slot (substituting `WhitePixel` if stale).

### 6.5 Pixel Format, Pipeline State (`PSO`) & `UniformSet` Mapping

#### Format Mapping (`VeldridExtensions.cs:117-162` -> Godot `RenderingDevice.DataFormat`)

| `osu-framework` Enum | Actual GPU Meaning in `VeldridExtensions.cs` | Godot `RenderingDevice.DataFormat` | Usage in osu! |
|---|---|---|---|
| `TexturePixelFormat.R8G8B8A8Float` | 8-bit normalized RGBA (`R8G8B8A8UNorm`) | `DataFormat.R8G8B8A8Unorm` | Default `TextureAtlas`, sprites, `BufferedContainer`, faux backbuffer |
| `TexturePixelFormat.R16Float` | 16-bit half-float red (`R16Float`) | `DataFormat.R16Sfloat` | Slider / `Path` SDF distance pre-pass (`Path.cs:318`) |
| `TexturePixelFormat.R8Float` | 8-bit normalized red (`R8UNorm`) | `DataFormat.R8Unorm` | Single-channel masks & `GodotVideoTexture` Y/U/V planes |
| `RenderBufferFormat.D16` | 16-bit depth | `DataFormat.D16Unorm` | `Path` / `BufferedDrawNodeSharedData` depth buffer |
| `RenderBufferFormat.D32` | 32-bit float depth | `DataFormat.D32Sfloat` | High-precision depth FBOs |
| `RenderBufferFormat.D24S8` | 24-bit depth + 8-bit stencil | `DataFormat.D24UnormS8Uint` (fallback `D32SfloatS8Uint`) | `BufferedContainer` masking & faux backbuffer |
| `RenderBufferFormat.D32S8` | 32-bit depth + 8-bit stencil | `DataFormat.D32SfloatS8Uint` (fallback `D24UnormS8Uint`) | Stencil + float depth FBOs |

#### 128-Bit PSO Cache (`GodotPsoCache`)
`rd.RenderPipelineCreate` pipelines are cached by a packed value-type `PsoKey`:
- `(ShaderRid, FramebufferFormatId, VertexFormatId, RenderPrimitive, BlendingParameters, BlendingMask, DepthInfo, StencilInfo)`
- **Critical GodotSharp Detail**: GodotSharp C# does **not** expose `vkCmdSetStencilReference` dynamically on `DrawList`. Therefore, `StencilInfo.TestValue` (`Reference`), `StencilInfo.Mask` (`CompareMask` / `WriteMask`), `TestFunction`, and pass/fail `StencilOperation`s are baked directly into `RDPipelineDepthStencilState` (both `FrontOp` and `BackOp`, matching `GraphicsPipeline.cs:143-152`) and included in `PsoKey`.
- `BlendingParameters.ConstantColor` / `OneMinusConstantColor` are mapped to `BlendFactor.ConstantColor` / `OneMinusConstantColor`; `BlendingMask` (`Red | Green | Blue | Alpha`) maps 1:1 to `RDPipelineColorBlendStateAttachment.WriteR/G/B/A` (crucial for `GameHost.DrawFrame()` line 539 where the front-to-back opaque pre-pass sets `Renderer.SetBlendMask(BlendingMask.None)` to write depth-only!).

#### Persistent `UniformSet` Cache (`GodotUniformSetCache`)
- In GodotSharp C#, `rd.UniformSetCreate(uniforms, shaderRid, shaderSet)` allocates from persistent descriptor pools (`p_linear_pool = false`, `rendering_device.cpp:10078`). Creating uncached `UniformSet`s every draw would leak VRAM and exhaust Vulkan descriptor pools.
- `GodotUniformSetCache` keys descriptor sets by `(ShaderLayoutHash / SetFormat, SetIndex, ResourceRid_0, SamplerRid_0)` and maintains a reverse dependency index `ResourceRid -> List<UniformSetKey>` so freeing or resizing any `GodotNativeTexture`, `GodotFrameBuffer`, or pooled buffer immediately calls `rd.FreeRid(uniformSetRid)` and purges stale entries.

### 6.6 Textures, `TextureAtlas` Sub-Rect Uploads, Mipmaps & `FFmpeg` `GodotVideoTexture`

1. **Sub-Rectangle Uploads (`TextureAtlas` & Glyph Uploads)**:
   - `osu-framework` packs UI sprites, skin elements, and `SharpFNT` font glyphs into 1024x1024–4096x4096 `TextureAtlas` pages (`TextureAtlas.cs`) via sub-rectangle `ITextureUpload`s (`upload.Bounds` != full texture).
   - Because Godot's `rd.TextureUpdate(texRid, layer, bytes)` requires the **entire** texture image (all mip levels tightly packed, `rendering_device.cpp:2284`), `GodotNativeTexture` handles sub-rect uploads cleanly in Phase 1:
     - Full-bounds upload (`Bounds == (0, 0, Width, Height)`): Direct `rd.TextureUpdate`.
     - Sub-rect upload: Writes the `Rgba32` sub-rect into a reusable power-of-two staging RD texture (`CanUpdateBit | CanCopyFromBit`) and executes **`rd.TextureCopy(stagingRid, texRid, Vector3.Zero, new Vector3(bounds.X, bounds.Y, 0), new Vector3(bounds.Width, bounds.Height, 1), 0, upload.Level, 0, 0)`** (destination created with `CanCopyToBit`).
2. **GPU Mipmap Generation (`IRenderer.MAX_MIPMAP_LEVELS = 3`)**:
   - Godot `RenderingDevice` provides no built-in `GenerateMipmaps` command (`TextureCopy` is 1:1 unscaled). Whenever a texture with `!manualMipmaps` finishes uploading dirty regions (`VeldridTexture.cs:377-381`), `GodotMipmapGenerator` creates/caches per-mip slice views via `rd.TextureCreateSharedFromSlice(new RDTextureView(), texRid, layer: 0, mipmap: m, mipmaps: 1, TextureSliceType.Slice2D)` (`m = 1..mipCount-1`) and runs a fast built-in fullscreen-triangle bilinear downsample pass (`mip m-1 -> mip m`), matching `servers/rendering/renderer_rd/storage_rd/texture_storage.cpp:1990-2015`.
3. **Samplers (`WrapMode` & `MipLevel`)**:
   - `GodotRenderer` pre-creates and caches `RDSamplerState` RIDs across `(TextureFilteringMode.{Linear, Nearest}, WrapModeS, WrapModeT, MinLod, MaxLod)`. Note that `osu-framework` implements sub-atlas UV wrapping inside `sh_TextureWrapping.h` via `g_WrapModeS`/`g_WrapModeT` in `g_GlobalUniforms`, while the hardware sampler defaults to `ClampToEdge` with `-0.9` shader LOD bias (`sh_Texture.fs:18`).
4. **3-Plane YUV420P Video Textures (`GodotVideoTexture`)**:
   - `VideoDecoder` (`FFmpeg.AutoGen`) decodes beatmap background videos into `VideoTextureUpload` (`AVFrame*` with 3 `R8` planes: `Y` at `W x H`, `U` at `W/2 x H/2`, `V` at `W/2 x H/2`, where `Frame->linesize[i] >= planeWidth` due to SIMD row padding).
   - Matching `VeldridVideoTexture.cs:41-83` and `GraphicsPipeline.cs:205-211`, `GodotVideoTexture` allocates **three `DataFormat.R8Unorm` RD textures**, strips FFmpeg row padding (`linesize[i]` -> tight `planeWidth` stride into a pooled upload buffer) before calling `rd.TextureUpdate`, and returns a 3-element `(TextureRid, SamplerRid)` resource list so `BindTexture(videoTex, unit: 0)` binds `Y`, `U`, `V` to texture units `0`, `1`, `2` (`set = 1, 2, 3` in `sh_yuv2rgb.h`).

---

## 7. Shader Pipeline (`Veldrid.SPIRV` -> Godot `RDShaderSpirV`)

### 7.1 End-to-End Shader Compilation Flow

Every shader in `osu.Framework/Resources/Shaders/` (`sh_Texture2D.vs`, `sh_Texture.fs`, `sh_Path.fs`, `sh_PathPrepass.fs`, `sh_Blur.fs`, `sh_CircularProgress.fs`, `sh_Grayscale.fs`, `sh_Video.fs`, etc.) and `osu.Game.Resources/Shaders/` (`sh_ArgonBarPath.fs`, `sh_CursorTrail.vs`, `sh_Flashlight.fs`, `sh_LegacyComboFire.fs`, `sh_LogoAnimation.fs`, `sh_RankedPlayBackground.fs`, `sh_SpinnerGlow.fs`, `sh_TriangleBorder.fs`, etc.) uses osu!'s custom GLSL 450 dialect with negative-to-positive descriptor sets (`set = -1` for `g_GlobalUniforms`) and separate `texture2D` + `sampler` bindings.

```mermaid
flowchart TD
    Src["Raw .vs / .fs from DllResourceStore (osu.Framework & osu.Game.Resources)"]
    Pre["GodotShaderPart Preprocessor\n1. Inject Internal/sh_Compatibility.h (#version 450)\n2. Inject Internal/sh_GlobalUniforms.h (set = -1)\n3. Resolve #include directives\n4. Wrap main() with Internal/sh_Vertex_Output.h & clean sh_Fragment_Output.h\n5. Shift all set = K by +|minSet| across combined VS+FS pair"]
    SpvCache{"Tier 1 Cache:\nShaderCompilationStore\n(SPIR-V + Reflection)"}
    Spirv["ppy.Veldrid.SPIRV:\nSpirvCompilation.CompileGlslToSpirv(VS & FS)\n+ Cross-stage ResourceLayout Reflection"]
    BinCache{"Tier 2 Cache:\nGodot Native Driver Binary\n(Vulkan / DXIL / MSL)"}
    CompileBin["rd.ShaderCompileBinaryFromSpirV(RDShaderSpirV)\n-> Write CacheStorage/godot_rd_bin/"]
    CreateGpu["rd.ShaderCreateFromBytecode(binaryBytes)\n(Executed on DrawThread via ScheduleExpensiveOperation)"]

    Src --> Pre --> SpvCache
    SpvCache -- Miss --> Spirv --> BinCache
    SpvCache -- Hit --> BinCache
    BinCache -- Miss --> CompileBin --> CreateGpu
    BinCache -- Hit --> CreateGpu
```

### 7.2 Three Critical Godot `RenderingDevice` Shader Rules

1. **Omit `VeldridShaderPart.WithPassthroughInput` (Avoid Fake Color Attachment Outputs!)**:
   - In `VeldridShader.cs:109` (`VeldridShaderPart.cs:158-193`), Veldrid works around a legacy **D3D11 `D3DCompile`** bug by injecting unused vertex outputs into the fragment shader as **extra color attachment outputs** (`layout(location = 1) out vec4 __unused_output_1;`, etc.)!
   - In Godot 4.7 `RenderingDevice`, `ShaderCreateFromSpirV` reflects fragment `StorageClassOutput` variables into `shader->fragment_output_mask`. Emitting `location = 1..4` fragment outputs causes `fragment_output_mask` (`0b11111`) to mismatch 1-attachment framebuffers (`0b00001`), failing `RenderPipelineCreate`!
   - Because Godot's Vulkan (native SPIR-V), D3D12 (Mesa `spirv_to_dxil`), and Metal (`SPIRV-Cross`) backends match stage interfaces strictly by explicit `layout(location = N)` decorations without D3D11's register-packing shift, `GodotShaderPart` replaces `{{ fragment_output_layout }}` and `{{ fragment_output_assignment }}` in `sh_Fragment_Output.h` with empty strings — keeping `fragment_output_mask == 0x1` on every shader.
2. **Joint VS + FS Descriptor Set Normalization (Preventing Cross-Stage `set` Collisions)**:
   - Upstream `VeldridShaderPart` (`VeldridShaderPart.cs:50-58`) shifts `set = K` per-file before pairing VS and FS. If a vertex shader declares a custom UBO at `set = 0` (`sh_Particle.vs:12`) and pairs with `sh_Texture.fs` declaring `m_Texture`/`m_Sampler` at `set = 0` (`sh_Texture.fs:10-11`), both shift to `set = 1` (`binding = 0` UBO in VS vs `binding = 0` Texture in FS), which collides in Vulkan SPIR-V! (`sh_CursorTrail.vs:13` manually used `set = 1` to avoid this).
   - `GodotShader` inspects the paired VS + FS declarations before SPIR-V compilation: `g_GlobalUniforms` always occupies **`set = 0, binding = 0`** (`UniformBuffer`, VS|FS), texture+sampler pairs `(texture2D @ binding 0, sampler @ binding 1)` occupy contiguous sets `1 .. T`, and user uniform/storage blocks occupy sets `T + 1 .. K` (rewriting any colliding VS/FS `set = N` automatically if both stages declare distinct resource kinds at the same set index). Total sets never exceed `5`, well within Godot 4.7's `MAX_UNIFORM_SETS = 16` (`rendering_device_commons.h:647`) and Vulkan/Metal desktop limits.
3. **Separate `Texture` + `Sampler` Uniforms**:
   - Every osu! texture set (`layout(set = S, binding = 0) uniform texture2D m_Tex; layout(set = S, binding = 1) uniform sampler m_Samp;`) maps cleanly to two `RDUniform` entries inside one `UniformSetCreate` call:
     - `binding = 0`: `RDUniform { UniformType = RenderingDevice.UniformType.Texture, Binding = 0 }` -> `AddId(textureRid)`
     - `binding = 1`: `RDUniform { UniformType = RenderingDevice.UniformType.Sampler, Binding = 1 }` -> `AddId(samplerRid)`

### 7.3 Vertex Format Reflection (`IVertex` -> `RDVertexAttribute`)

`osu-framework` defines vertex layouts declaratively via `[VertexMember(count, VertexAttribPointerType)]` on `unmanaged` structs (`TexturedVertex2D`, `UncolouredVertex2D`, `Vertex2D`, `TexturedVertex3D`, `ParticleVertex2D`, `TimedTexturedVertex2D` in `osu.Framework/Graphics/Rendering/Vertices/`). `GodotVertexLayoutCache` reflects each `TVertex` once and calls `rd.VertexFormatCreate(RDVertexAttribute[])`:

| `[VertexMember]` `(Count, Type, Normalized)` | Byte Size | Godot `RenderingDevice.DataFormat` | Example Field in `TexturedVertex2D` (Stride = 40 B) |
|---|---|---|---|
| `(1, Float, false)` | 4 B | `DataFormat.R32Sfloat` | `BackbufferDrawDepth` (`location = 5`, offset 36) |
| `(2, Float, false)` | 8 B | `DataFormat.R32G32Sfloat` | `Position` (`loc = 0`, off 0), `TexturePosition` (`loc = 2`, off 12), `BlendRange` (`loc = 4`, off 28) |
| `(3, Float, false)` | 12 B | `DataFormat.R32G32B32Sfloat` | `TexturedVertex3D.Position` |
| `(4, Float, false)` | 16 B | `DataFormat.R32G32B32A32Sfloat` | `Colour` when `Color4` float (`loc = 1`), `TextureRect` (`loc = 3`, off 20) |
| `(4, UnsignedByte, true)` | 4 B | `DataFormat.R8G8B8A8Unorm` | Packed 32-bit RGBA vertex colors |

*Note*: Every `RDVertexAttribute` sets `Stride = (uint)Unsafe.SizeOf<TVertex>()` and `Frequency = RenderingDevice.VertexFrequency.Vertex`.

---

## 8. Windowing, Input (`ISDLWindow`), IME & Platform Services

### 8.1 Implementing `ISDLWindow` Directly on `GodotWindow`

A major discovery in `osu.Framework/Platform/ISDLWindow.cs` (`lines 13-51`) is that **`ISDLWindow` contains zero SDL types** — every event and property uses pure `osuTK` and `osu.Framework.Input` types (`osuTK.Vector2`, `osuTK.Input.Key`, `osuTK.Input.MouseButton`, `JoystickButton`, `JoystickAxisSource`, `Touch`, `CursorState`, `TextInputProperties`).

By implementing `ISDLWindow` on `GodotWindow` (unlocked via `[InternalsVisibleTo("osu.Framework.Godot")]`), **`osu-framework`'s entire upstream input handler stack works 100% unmodified**:
- `KeyboardHandler` (scancode/keycode bindings, modifier tracking, key repeat filtering)
- `MouseHandler` (absolute & relative motion, `Sensitivity` scaling, `FeedbackMousePositionChange` clamping, wheel precision)
- `TouchHandler` (multi-touch gameplay & UI gestures)
- `JoystickHandler` (gamepad buttons, triggers, and analog sticks for mania/taiko/UI)
- `SDLWindowTextInput` (text boxes, search bar, chat, CJK IME composition underline & candidate window positioning)
- `OpenTabletDriverHandler` (direct raw USB HID tablet driver — depends only on `IWindow.Resized`, `IsActive`, `ClientSize`)
- `MidiHandler` (`ppy.managed-midi` — zero window coupling)
- Plus `GodotPenHandler : InputHandler` translating `InputEventMouseMotion.Pressure` / `Tilt` / `PenInverted` for OS-driver stylus input (replacing `SDL3Window`-coupled `PenHandler`).

### 8.2 Godot `DisplayServer` / `InputEvent` -> `ISDLWindow` Mapping Matrix

| `IWindow` / `ISDLWindow` Contract | Godot 4.7 API Implementation |
|---|---|
| `ClientSize` / `Size` / `Scale` | `DisplayServer.WindowGetSize()` (physical drawable pixels); `Scale = DisplayServer.ScreenGetScale(currentScreen)` |
| `Position` | `DisplayServer.WindowGetPosition()` / `WindowSetPosition()` |
| `WindowMode` (`Windowed`, `Borderless`, `Fullscreen`) | `Windowed` -> `WindowMode.Windowed` + `WindowFlags.Borderless = false`; `Borderless` -> `WindowMode.Fullscreen` (or maximized borderless); `Fullscreen` -> `DisplayServer.WindowMode.ExclusiveFullscreen` |
| `WindowState` (`Normal`, `Minimised`, `Maximised`) | `DisplayServer.WindowGetMode()` / `WindowSetMode()` + `NotificationWMWindowFocusIn`/`Out` |
| `Displays` / `PrimaryDisplay` / `CurrentDisplayMode` | Enumerated via `DisplayServer.GetScreenCount()`, `ScreenGetPosition(i)`, `ScreenGetSize(i)`, `ScreenGetRefreshRate(i)`, `GetPrimaryScreen()` |
| `CursorState` (`Default`, `Hidden`, `Confined`) & `RelativeMouseMode` | `RelativeMouseMode == true` -> `Input.MouseMode = MouseModeEnum.Captured` (dispatches `InputEventMouseMotion.Relative` to `MouseMoveRelative`); otherwise maps `(Hidden, Confined)` to `Visible` / `Hidden` / `Confined` / `ConfinedHidden` (`CursorConfineRect` enforced via `Input.WarpMouse` clamping when sub-window rect is requested) |
| `UpdateMousePosition(Vector2 pos)` | `Input.WarpMouse(new Godot.Vector2(pos.X, pos.Y))` (invoked by `MouseHandler.FeedbackMousePositionChange` when leaving relative mode) |
| `KeyDown` / `KeyUp` / `CapsLockPressed` | `InputEventKey` (`!Echo`): maps `PhysicalKeycode` (fallback `Keycode`) -> `osuTK.Input.Key` so WASD/mania positional bindings remain layout-independent across QWERTY/AZERTY/Dvorak, while `ReadableKeyCombinationProvider` queries `DisplayServer.KeyboardGetKeycodeFromPhysical` |
| `TextInput` & CJK IME (`StartTextInput`, `SetTextInputRect`, `TextEditing`) | `StartTextInput` -> `DisplayServer.WindowSetImeActive(true)`; `SetTextInputRect` -> `DisplayServer.WindowSetImePosition(new Vector2I((int)r.X, (int)r.Bottom))`; `Node.NotificationOsImeUpdate` -> `DisplayServer.ImeGetText()` + `ImeGetSelection()` -> `TextEditing(text, sel.X, sel.Y - sel.X)`; committed `InputEventKey.Unicode != 0` (when no Ctrl/Alt command) -> `TextInput(char.ConvertFromUtf32((int)unicode))` |
| `MouseMove` / `MouseDown` / `MouseUp` / `MouseWheel` | `InputEventMouseMotion` (`Position` -> `MouseMove`, `Relative` -> `MouseMoveRelative`); `InputEventMouseButton` (`Left`/`Right`/`Middle`/`XButton1`/`XButton2`; `WheelUp`/`Down`/`Left`/`Right` with `Factor` + `InputEventPanGesture` `precise: true` -> `MouseWheel`) |
| `DragDrop` (`.osz`, `.osk`, `.osr`, `.osu` import) | `GetTree().Root.FilesDropped += files => { foreach (var f in files) DragDrop?.Invoke(f); }` |
| `SetIconFromStream(Stream)` | `SixLabors.ImageSharp.Image.Load<Rgba32>(stream)` -> `Godot.Image.CreateFromData(w, h, false, Format.Rgba8, bytes)` -> `DisplayServer.SetIcon(img)` |
| `AllowScreenSuspension` | `DisplayServer.ScreenSetKeepOn(!allowSuspension)` (automatically prevents OS screen dimming during beatmap playback & autoplay!) |
| `OpenFileExternally` / `OpenUrlExternally` / `PresentFileExternally` | `OS.ShellOpen(pathOrUrl)` and `OS.ShellShowInFileManager(filename, openFolder: false)` |
| `GodotClipboard : Clipboard` | `DisplayServer.ClipboardGet()` / `ClipboardSet(text)`; image paste/copy via `DisplayServer.ClipboardHasImage()` -> `ClipboardGetImage()` <-> `SixLabors.ImageSharp.Image<Rgba32>` (enabling beatmap editor & skin editor image paste!) |

---

## 9. `OsuGameGodot` Host Adapter (Replacing `osu.Desktop`)

`osu.Desktop` (`reference/osu/osu.Desktop`, only 18 `.cs` files) is the platform-specific wrapper around `osu.Game`. `hosts/osu.Godot/OsuGameGodot.cs` replaces `osu.Desktop` cleanly inside Godot:

| `osu.Desktop` Component | Disposition in `hosts/osu.Godot` |
|---|---|
| `Program.cs` CLI flags (`--tournament`, `--debug-client-id`, file/URL args) | Parsed via `OS.GetCmdlineUserArgs()` (after `--`) and `OS.GetCmdlineArgs()` inside `GodotOsuHostNode._Ready()`. Supports launching either `OsuGameGodot` or `TournamentGame` (`osu.Game.Tournament`). |
| Single-instance IPC (`NamedPipeIpcProvider` + `LegacyTcpIpcProvider`) | Preserved 100% via `GodotGameHost` (`OsuSchemeLinkIPCChannel` for `osu://` links and `ArchiveImportIPCChannel` for double-clicking `.osz`/`.osk`/`.osr` files; secondary instance forwards IPC and calls `GetTree().Quit(0)`). |
| `StableStorage` (`GetStorageForStableInstall()`) | Preserved in `OsuGameGodot` (Windows Registry + `%LOCALAPPDATA%\osu!` / `~/.osu` probe), enabling one-click import of beatmaps, skins, scores, and collections from osu!stable. |
| `VelopackUpdateManager` | Replaced by `NoActionUpdateManager` (`osu.Game/Updater/NoActionUpdateManager.cs`). |
| `SDL3BatteryInfo` / `SDL2BatteryInfo` | Replaced by **`GodotBatteryInfo : BatteryInfo`** reading `Godot.OS.GetPowerState()` (`OnBattery` / `Charging` / `Charged`) and `Godot.OS.GetPowerPercentLeft() / 100.0`. |
| `DiscordRichPresence`, `HighPerformanceSessionManager`, `OsuWebSocketProvider` | Reused directly from `osu.Desktop` (or linked `.cs` files — zero SDL/Veldrid coupling; `GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency` during gameplay via `HighPerformanceSessionManager`). |
| `GameplayWinKeyBlocker` / `ElevatedPrivilegesChecker` | Reused on Windows (`#if GODOT_WINDOWS` / `OperatingSystem.IsWindows()`). |

---

## 10. User Storage, Configuration & Coexistence with Native osu!lazer

- **Default Storage Root**: `GodotGameHost` uses `DesktopStorage` rooted at standard OS application data (`%APPDATA%\osu` on Windows, `~/.local/share/osu` on Linux, `~/Library/Application Support/osu` on macOS) when `gameName == "osu"`, or `%APPDATA%\osu-godot` in development (`DEBUG` / `--isolated-storage`) so developers can test cleanly without mutating their live osu!lazer `client.realm` database, while optionally pointing at an existing osu!lazer data folder (`custom_data_path` in `storage.ini`) to load tens of thousands of real beatmaps and skins immediately without re-importing.
- **Shader Binary Cache**: Stored under `<CacheStorage>/shaders/` (Tier 1 `ShaderCompilationStore` SPIR-V/reflection cache) and `<CacheStorage>/godot_rd_shaders_{driver}_{apiVer}_{gpu}/` (Tier 2 `rd.ShaderCompileBinaryFromSpirV` native Vulkan/DXIL/MSL container binaries, isolated per active rendering driver so Vulkan and Direct3D 12 runs can share a single osu! storage directory without container format collisions), making second-launch startup near-instantaneous.

---

## 13. Empirical Implementation Notes (Verified on Godot 4.7.2 + .NET 10)

Live runtime verification of full `hosts/osu.Godot` (`IntroTriangles -> MainMenu -> Realm v53 Beatmap Import -> SoloSongSelect -> ReplayPlayer Autoplay`) across **Vulkan 1.4** and **Direct3D 12** surfaced five critical implementation invariants implemented in `osu.Framework.Godot`:

1. **Never Prune Vertex Formats by `RenderingDevice.ShaderGetVertexInputAttributeMask`**:
   Godot 4.7's SPIR-V reflection omits vertex inputs decorated with `RelaxedPrecision` (`lowp` / `mediump` in GLSL, such as `lowp vec4 m_Colour` at `location = 1` and `mediump vec2 m_BlendRange` at `location = 4` in `sh_Texture2D.vs`, returning mask `0x2D` instead of `0x3F`). Pruning `RDVertexAttribute` entries against that mask causes unbound locations to inherit stale formats from earlier pipelines (e.g., `PathVertex`'s `R32G32Sfloat`, zeroing the blue channel). `GodotVertexLayoutCache` always registers every `[VertexMember]` attribute of `TVertex` onto interleaved `Binding = 0`.
2. **Explicit `BlendingMask.All` Initialization on `BeginFrame`**:
   In `Debug` builds of `osu.Framework`, `Renderer.BypassFrontToBackPass` defaults to `true`, skipping the front-to-back pass's `SetBlendMask(BlendingMask.All)` call while leaving `Renderer.CurrentBlendingMask` at `default(BlendingMask)` (`0` / `None`). `GodotRenderer.BeginFrame` resets `activeBlendMask = BlendingMask.All` and calls `SetBlendMask(BlendingMask.All)`.
3. **Main-Thread Marshaling for `DisplayServer` and `Input` Mutations**:
   In `ExecutionMode.MultiThreaded`, `OsuGame` mutates `IWindow.Title`, `CursorState`, and `FrameSync` from `UpdateThread` (for instance, during `Player.LoadComplete` when `UserActivity` updates the window title). On Windows, calling `DisplayServer.WindowSetTitle` directly from `UpdateThread` invokes cross-thread Win32 `SetWindowTextW` (`SendMessageW(WM_SETTEXT)`), which can deadlock against the main window thread. `GodotWindow.InvokeOnMainThread` queues cross-thread `DisplayServer` and `Godot.Input` mutations and drains them deterministically at the start of `PumpMainLoopStep()`.
4. **Per-Frame Multi-Slot Staging Texture Pool for Sub-Rect Atlas Uploads**:
   Godot 4.7's `RenderingDevice.TextureUpdate` updates an entire texture slice rather than a sub-rectangle. To upload multiple glyph/sprite sub-regions of identical `(Format, Width, Height)` within a single frame (recorded into `FrameCommandBuffer` and replayed before `DrawListBegin`) without overwriting an earlier upload's staging pixels, `GodotRenderer` pools reusable staging textures per `(Format, Width, Height)` and advances a per-frame slot cursor reset in `BeginFrame()`.
5. **End-of-Frame Retirement & `trackedOwnedRids` Deregistration**:
   When a `GodotFrameBuffer` (`BufferedContainer` or `Path` offscreen FBO) resizes mid-frame after an earlier pass already sampled its previous texture `Rid`, freeing that `Rid` immediately invalidates queued `TextureCopy` / `UniformSet` commands. `GodotRenderer.RetireRidAfterFrameFlush` defers `FreeRid` until after the frame's `DrawList` replay completes and removes the `Rid` from `trackedOwnedRids` so shutdown teardown achieves zero `FreeRid` warnings and zero leaked `RenderingDevice` resources.
