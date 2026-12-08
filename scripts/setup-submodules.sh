#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
MODE="${1:-apply}"

SUBMODULES=("osu-framework" "osu" "osu-resources")

if [[ "$MODE" != "--revert" ]]; then
    for name in "${SUBMODULES[@]}"; do
        if [[ ! -e "$REPO_ROOT/submodules/$name/.git" ]]; then
            echo "[INIT] Initializing Git submodules..."
            git -C "$REPO_ROOT" submodule update --init
            break
        fi
    done
fi

for name in "${SUBMODULES[@]}"; do
    sub_dir="$REPO_ROOT/submodules/$name"
    patch_file="$REPO_ROOT/patches/$name.patch"

    if [[ "$MODE" == "--revert" ]]; then
        if git -C "$sub_dir" apply --reverse --check --whitespace=nowarn "$patch_file" >/dev/null 2>&1; then
            git -C "$sub_dir" apply --reverse --whitespace=nowarn "$patch_file"
            echo "[REVERTED] patches/$name.patch reverted in submodules/$name."
        else
            echo "[SKIP] patches/$name.patch is not currently applied in submodules/$name."
        fi
        continue
    fi

    if git -C "$sub_dir" apply --reverse --check --whitespace=nowarn "$patch_file" >/dev/null 2>&1; then
        echo "[OK] patches/$name.patch is already applied in submodules/$name."
        continue
    fi

    git -C "$sub_dir" apply --check --whitespace=nowarn "$patch_file"
    git -C "$sub_dir" apply --whitespace=nowarn "$patch_file"
    echo "[APPLIED] patches/$name.patch -> submodules/$name."
done
