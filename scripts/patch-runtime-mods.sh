#!/usr/bin/env bash
# Stage the official Vintage Story mods with Optimum's runtime patches applied.
#
# Usage: patch-runtime-mods.sh [--verify-official] <mods-dir> [<donor-dir>]
#
# Writes into <mods-dir>:
#   VSEssentials.dll, VSSurvivalMod.dll (+ .pdb)  official mods patched with the runtime donors
#   VSCreativeMod.dll                             official, unchanged (no runtime patches target it)
# Writes into <donor-dir>, when given:
#   VSEssentials.Donor.dll, VSSurvivalMod.Donor.dll (+ .pdb)
#
# The baseline is always the protected snapshot in .vanilla/win-x64/runtime-donors/Mods,
# the same assemblies the runtime donors are decompiled from. --verify-official requires
# the mods already in <mods-dir> to be byte-identical to that snapshot, so a package never
# ships patched mods built for a different client than the one it stages.
set -euo pipefail

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$script_dir/.." && pwd)"
configuration="${CONFIGURATION:-Release}"

verify_official=0
if [[ "${1:-}" == "--verify-official" ]]; then
    verify_official=1
    shift
fi
if [[ $# -lt 1 || $# -gt 2 ]]; then
    echo "Usage: $0 [--verify-official] <mods-dir> [<donor-dir>]" >&2
    exit 2
fi
mods_dir="$1"
donor_dir="${2:-}"

snapshot_dir="$repo_root/.vanilla/win-x64/runtime-donors"
snapshot_manifest="$snapshot_dir/runtime-donor-manifest.sha256"
donor_root="$repo_root/.build/runtime-donors"
mods=(VSEssentials:vsessentials VSSurvivalMod:vssurvivalmod)

sha256_of() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$1" | cut -d' ' -f1
    else
        shasum -a 256 "$1" | cut -d' ' -f1
    fi
}

snapshot_hash() {
    awk -v path="./Mods/$1" '$2 == path { print $1 }' "$snapshot_manifest"
}

if [[ ! -d "$mods_dir" ]]; then
    echo "Error: mods directory not found: $mods_dir" >&2
    exit 1
fi
if [[ ! -f "$snapshot_manifest" ]]; then
    echo "Error: runtime donor snapshot not found in $snapshot_dir. Run scripts/bootstrap.sh first." >&2
    exit 1
fi

# Check the client before the donor build, so a mismatch fails fast.
if [[ "$verify_official" == "1" ]]; then
    for name in VSEssentials VSSurvivalMod VSCreativeMod; do
        expected="$(snapshot_hash "$name.dll")"
        if [[ -z "$expected" || ! -f "$mods_dir/$name.dll" || "$(sha256_of "$mods_dir/$name.dll")" != "$expected" ]]; then
            echo "Error: $mods_dir/$name.dll does not match the official mod the runtime donors are built from ($snapshot_dir)." >&2
            echo "If the client cache was modified, delete it and re-run packaging. If the client is a different Vintage Story build, bootstrap that version first." >&2
            exit 1
        fi
    done
fi

# Pin both paths: make exports command-line variables such as VANILLA_DIR to recipes,
# and the donors must always come from the protected snapshot.
VANILLA_DIR="$repo_root/.vanilla/win-x64/vintagestory" \
RUNTIME_DONOR_DIR="$snapshot_dir" \
CONFIGURATION="$configuration" \
    bash "$script_dir/prepare-runtime-donors.sh"

work_dir="$(mktemp -d "${TMPDIR:-/tmp}/optimum-runtime-mods.XXXXXX")"
trap 'rm -rf "$work_dir"' EXIT

for entry in "${mods[@]}"; do
    name="${entry%%:*}"
    key="${entry##*:}"
    donor="$donor_root/$name/bin/$configuration/net10.0/$name.dll"
    if [[ ! -f "$donor" ]]; then
        echo "Error: runtime donor not found: $donor" >&2
        exit 1
    fi
    # Each mod gets its own output directory so Cecil never resolves a sibling DLL.
    out="$work_dir/$name"
    mkdir -p "$out"
    dotnet run --project "$repo_root/Optimum.Patcher" -c Release -- \
        --mod "$key" "$snapshot_dir/Mods/$name.dll" "$donor" "$out/$name.dll"
done

for entry in "${mods[@]}"; do
    name="${entry%%:*}"
    # Never leave an older .pdb next to a newly patched DLL.
    rm -f "$mods_dir/$name.pdb"
    cp -f "$work_dir/$name/$name.dll" "$mods_dir/"
    if [[ -f "$work_dir/$name/$name.pdb" ]]; then
        cp -f "$work_dir/$name/$name.pdb" "$mods_dir/"
    fi
    if [[ -n "$donor_dir" ]]; then
        mkdir -p "$donor_dir"
        donor="$donor_root/$name/bin/$configuration/net10.0/$name"
        rm -f "$donor_dir/$name.Donor.pdb"
        cp -f "$donor.dll" "$donor_dir/$name.Donor.dll"
        if [[ -f "$donor.pdb" ]]; then
            cp -f "$donor.pdb" "$donor_dir/$name.Donor.pdb"
        fi
    fi
done
cp -f "$snapshot_dir/Mods/VSCreativeMod.dll" "$mods_dir/"
