#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Initializes upstream osu! Git submodules and idempotently applies osu-godot surgical patches.
.PARAMETER Revert
    Reverts the osu-godot patches in all submodules back to clean upstream HEAD.
#>
[CmdletBinding()]
param(
    [switch]$Revert
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

$targets = @(
    @{ Name = "osu-framework"; Path = "submodules/osu-framework"; Patch = "patches/osu-framework.patch" },
    @{ Name = "osu";           Path = "submodules/osu";           Patch = "patches/osu.patch" },
    @{ Name = "osu-resources"; Path = "submodules/osu-resources"; Patch = "patches/osu-resources.patch" }
)

if (-not $Revert) {
    foreach ($t in $targets) {
        $subDir = Join-Path $repoRoot $t.Path
        if (-not (Test-Path (Join-Path $subDir ".git"))) {
            Write-Host "[INIT] Initializing Git submodules..."
            git -C $repoRoot submodule update --init
            break
        }
    }
}

foreach ($t in $targets) {
    $subDir = Join-Path $repoRoot $t.Path
    $patchFile = Join-Path $repoRoot $t.Patch

    if (-not (Test-Path $patchFile)) {
        throw "Patch file not found: $patchFile"
    }

    if ($Revert) {
        git -C $subDir apply --reverse --check --whitespace=nowarn $patchFile 2>$null
        if ($LASTEXITCODE -eq 0) {
            git -C $subDir apply --reverse --whitespace=nowarn $patchFile
            Write-Host "[REVERTED] $($t.Patch) reverted in $($t.Path)."
        } else {
            Write-Host "[SKIP] $($t.Patch) is not currently applied in $($t.Path)."
        }
        continue
    }

    # Check if already applied
    git -C $subDir apply --reverse --check --whitespace=nowarn $patchFile 2>$null
    if ($LASTEXITCODE -eq 0) {
        Write-Host "[OK] $($t.Patch) is already applied in $($t.Path)."
        continue
    }

    # Verify clean applicability and apply
    git -C $subDir apply --check --whitespace=nowarn $patchFile
    if ($LASTEXITCODE -ne 0) {
        throw "Failed pre-check applying $($t.Patch) to $($t.Path). Inspect 'git -C $($t.Path) status'."
    }

    git -C $subDir apply --whitespace=nowarn $patchFile
    if ($LASTEXITCODE -ne 0) {
        throw "Failed applying $($t.Patch) to $($t.Path)."
    }

    Write-Host "[APPLIED] $($t.Patch) -> $($t.Path)."
}
