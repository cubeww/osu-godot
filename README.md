# osu-godot

Run **osu! (lazer)** natively inside **Godot 4.7+ (.NET 10)** via **`osu.Framework.Godot`** — a `DisplayServer`, `Input`, and low-level `RenderingDevice` (Vulkan / Direct3D 12 / Metal) backend for `osu!framework` with zero-copy `Texture2Drd` presentation and 1000 Hz `ManagedBass` audio.

![osu!lazer running inside Godot 4.7 Editor](docs/images/preview.jpg)

## Requirements

- **Godot Engine 4.7+ .NET (Mono)** (Forward+ or Mobile renderer)
- **.NET 10 SDK** (`net10.0`, `C# 14`)
- Local `GodotSharp/Tools/nupkgs` path configured in `nuget.config` (if using a non-NuGet.org Godot build)

## Quick Start

```powershell
# 1. Initialize upstream submodules and apply surgical hosting patches
pwsh -File scripts/setup-submodules.ps1   # Linux/macOS: ./scripts/setup-submodules.sh

# 2. Build solution
dotnet build osu-godot.sln

# 3. Run in Godot (Vulkan default / D3D12 / Production server login)
godot --path hosts/osu.Godot
godot --rendering-driver d3d12 --path hosts/osu.Godot
godot --path hosts/osu.Godot -- --production

# 4. Export standalone Release executable (requires 4.7+ .NET Export Templates)
godot --headless --path hosts/osu.Godot --export-release "Windows Desktop" artifacts/release/osu-godot.exe
```

## Project Layout

```text
osu-godot/
├── src/osu.Framework.Godot/   # Godot DisplayServer + Main RenderingDevice backend for osu!framework
├── hosts/osu.Godot/           # Godot 4.7+ host project running OsuGameGodot & TournamentGame
├── submodules/                # Pinned upstream Git submodules (osu, osu-framework, osu-resources)
├── patches/                   # Minimal upstream hosting & visibility patches (<30 LOC)
├── scripts/                   # Cross-platform submodule init & idempotent patch scripts
└── docs/                      # Detailed system architecture and roadmap
```

## Documentation & Credits

- [Architecture Specification](docs/ARCHITECTURE.md) | [Implementation Roadmap](docs/ROADMAP.md)
- Built upon [Godot Engine](https://github.com/godotengine/godot), [ppy/osu](https://github.com/ppy/osu), [ppy/osu-framework](https://github.com/ppy/osu-framework), and [ppy/osu-resources](https://github.com/ppy/osu-resources).
