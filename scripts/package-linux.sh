#!/usr/bin/env bash
# Builds a ready-to-run Optimum package for Linux (x64). Downloads the official
# Vintage Story Linux client, overlays the optimized DLLs, renames the launcher
# to Optimum, and packages as tar.gz (default), zip, or AppImage. Pass
# --format none to stop after the staged folder and skip the archive, which is
# what the installer wants (it copies the folder into place, it does not need a
# tarball it would only delete).
# Requires a successful build first (dotnet build VintageStory.slnx -c Release).
#
# Usage:
#   ./scripts/package-linux.sh
#   ./scripts/package-linux.sh --format zip --output ~/releases
#   ./scripts/package-linux.sh --format appimage
#   ./scripts/package-linux.sh --client-archive /path/to/vs_client_linux-x64_1.22.8.tar.gz

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"

# Colors
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[0;33m'
CYAN='\033[0;36m'
BOLD='\033[1m'
DIM='\033[2m'
RESET='\033[0m'

# Defaults
FORMAT="targz"
OUTPUT_DIR="$REPO_ROOT"
VERSION="$(python3 -c "import json;print(json.load(open('$(dirname "$0")/../forks.json'))['vintageStoryVersion'])" 2>/dev/null || echo 1.23.0-rc.1)"
CLIENT_ARCHIVE=""

while [[ $# -gt 0 ]]; do
    case "$1" in
        --format)       FORMAT="$2"; shift 2 ;;
        --output)       OUTPUT_DIR="$2"; shift 2 ;;
        --version)      VERSION="$2"; shift 2 ;;
        --client-archive) CLIENT_ARCHIVE="$2"; shift 2 ;;
        *) echo "Unknown option: $1" >&2; exit 1 ;;
    esac
done

if [[ "$FORMAT" != "targz" && "$FORMAT" != "zip" && "$FORMAT" != "appimage" && "$FORMAT" != "none" ]]; then
    echo "Error: --format must be 'targz', 'zip', 'appimage', or 'none'" >&2
    exit 1
fi

# ============================================================================
# Prerequisite checks
# ============================================================================

check_cmd() { command -v "$1" &>/dev/null; }

APPIMAGETOOL_PATH=""

check_appimage_prereqs() {
    local missing=()

    # appimagetool
    if check_cmd appimagetool; then
        APPIMAGETOOL_PATH="appimagetool"
    elif [[ -x "$REPO_ROOT/.tools/appimagetool" ]]; then
        APPIMAGETOOL_PATH="$REPO_ROOT/.tools/appimagetool"
    else
        missing+=("appimagetool")
    fi

    # file (used by appimagetool internally, almost always present)
    if ! check_cmd file; then
        missing+=("file")
    fi

    if [[ ${#missing[@]} -eq 0 ]]; then return 0; fi

    printf "\n${BOLD}  AppImage prerequisites${RESET}\n\n"

    for tool in "${missing[@]}"; do
        printf "    ${RED}✗${RESET}  %s\n" "$tool"
    done
    echo ""

    # Offer to install
    for tool in "${missing[@]}"; do
        case "$tool" in
            appimagetool)
                printf "  ${YELLOW}appimagetool${RESET} not found.\n"
                printf "  Download to .tools/? [Y/n] "
                local reply
                read -r reply
                reply="${reply:-Y}"
                if [[ "$reply" =~ ^[Yy] ]]; then
                    install_appimagetool
                else
                    echo "Error: appimagetool required for --format appimage" >&2
                    echo "  Install: https://github.com/AppImage/appimagetool/releases" >&2
                    echo "  Or: sudo apt install appimagetool" >&2
                    exit 1
                fi
                ;;
            file)
                printf "  ${YELLOW}file${RESET} command not found.\n"
                printf "  Install with: sudo apt install file\n"
                printf "  Install now? [Y/n] "
                local reply2
                read -r reply2
                reply2="${reply2:-Y}"
                if [[ "$reply2" =~ ^[Yy] ]]; then
                    sudo apt install -y file
                    if ! check_cmd file; then
                        echo "Error: failed to install 'file'" >&2
                        exit 1
                    fi
                else
                    echo "Error: 'file' command required for AppImage creation" >&2
                    exit 1
                fi
                ;;
        esac
    done
}

install_appimagetool() {
    local tools_dir="$REPO_ROOT/.tools"
    mkdir -p "$tools_dir"
    local url="https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage"
    printf "  Downloading appimagetool...\n"
    curl -L --fail -o "$tools_dir/appimagetool" "$url"
    chmod +x "$tools_dir/appimagetool"
    APPIMAGETOOL_PATH="$tools_dir/appimagetool"
    printf "    ${GREEN}✓${RESET} appimagetool installed to .tools/\n\n"
}

# Run AppImage prereq check early if needed
if [[ "$FORMAT" == "appimage" ]]; then
    check_appimage_prereqs
fi

# ============================================================================
# Build output verification
# ============================================================================

BUILD_OUT="$REPO_ROOT/build/Vintagestory/bin/Release/net10.0"
LIB_OUT="$REPO_ROOT/build/VintagestoryLib/bin/Release/net10.0"
MOD_OUT="$REPO_ROOT/bin/Release/net10.0"

if [[ ! -f "$LIB_OUT/VintagestoryLib.dll" ]]; then
    echo "Error: build output not found. Run: dotnet build VintageStory.slnx -c Release" >&2
    exit 1
fi
PATCHED_LIB="$LIB_OUT/VintagestoryLib-patched.dll"

# ============================================================================
# 1. Resolve the official Linux client archive if extraction needs it
# ============================================================================

ZIP_CACHE="$REPO_ROOT/.vanilla/archives"
if [[ -z "$CLIENT_ARCHIVE" ]]; then
    CLIENT_ARCHIVE="$ZIP_CACHE/vs_client_linux-x64_${VERSION}.tar.gz"
fi

# Verify the archive against the checksums pinned in forks.json, under its official name.
repo_root="$REPO_ROOT"
version="$VERSION"
# shellcheck source=scripts/_vanilla_pins.sh
source "$REPO_ROOT/scripts/_vanilla_pins.sh"
OFFICIAL_ARCHIVE_NAME="vs_client_linux-x64_${VERSION}.tar.gz"

ensure_client_archive() {
    mkdir -p "$ZIP_CACHE"
    if [[ -f "$CLIENT_ARCHIVE" ]]; then
        if verify_pinned_archive "$CLIENT_ARCHIVE" "$OFFICIAL_ARCHIVE_NAME"; then
            echo "Using cached $CLIENT_ARCHIVE"
            return
        fi
        if [[ "$CLIENT_ARCHIVE" != "$ZIP_CACHE/$OFFICIAL_ARCHIVE_NAME" ]]; then
            echo "The archive passed with --client-archive was rejected." >&2
            exit 1
        fi
        echo "The cached archive is not the official build; downloading it again." >&2
        rm -f "$CLIENT_ARCHIVE"
    fi
    URL="https://cdn.vintagestory.at/gamefiles/stable/vs_client_linux-x64_${VERSION}.tar.gz"
    echo "Downloading $URL"
    PARTIAL="$CLIENT_ARCHIVE.partial"
    if curl -L --fail --retry 5 --retry-delay 2 --retry-connrefused -C - -o "$PARTIAL" "$URL"; then
        if ! verify_pinned_archive "$PARTIAL" "$OFFICIAL_ARCHIVE_NAME"; then
            rm -f "$PARTIAL"
            echo "The download was discarded. Check your network for a proxy that rewrites downloads." >&2
            exit 1
        fi
        mv -f "$PARTIAL" "$CLIENT_ARCHIVE"
    else
        echo "Download failed: $URL" >&2
        exit 1
    fi
}

# ============================================================================
# 2. Extract the base install (vintagestory/) once
# ============================================================================

BASE_ROOT="$REPO_ROOT/.vanilla/linux-x64"
VANILLA_DIR="$BASE_ROOT/vintagestory"
EXTRACTED_FRESH=0

# Re-extract when the cached client's own version marker doesn't match what
# we're packaging - a directory left over from packaging a different VERSION
# looks present but ships the wrong VintagestoryLib.vanilla.dll underneath
# every Cecil patch (same class of bug fixed in bootstrap.sh's .vanilla/win-x64
# handling; this is package-linux.sh's own separate cache, not shared with it).
EXTRACTED_VERSION=""
if [[ -d "$VANILLA_DIR/assets" ]]; then
    EXTRACTED_VERSION="$(find "$VANILLA_DIR/assets" -maxdepth 1 -name 'version-*.txt' 2>/dev/null \
        | head -1 | sed -E 's#.*/version-([0-9.]+)\.txt#\1#')"
fi

if [[ ! -d "$VANILLA_DIR" ]]; then
    ensure_client_archive
    mkdir -p "$BASE_ROOT"
    echo "Extracting to $BASE_ROOT"
    tar -xzf "$CLIENT_ARCHIVE" -C "$BASE_ROOT"
    EXTRACTED_FRESH=1
elif [[ -n "$EXTRACTED_VERSION" && "$EXTRACTED_VERSION" != "$VERSION" ]]; then
    ensure_client_archive
    echo "Cached linux-x64 client is $EXTRACTED_VERSION, requested $VERSION - re-extracting"
    rm -rf "$BASE_ROOT"
    mkdir -p "$BASE_ROOT"
    tar -xzf "$CLIENT_ARCHIVE" -C "$BASE_ROOT"
    EXTRACTED_FRESH=1
fi

if [[ ! -d "$VANILLA_DIR" ]]; then
    echo "Error: extraction failed, $VANILLA_DIR not found" >&2
    exit 1
fi
if [[ "$EXTRACTED_FRESH" == "1" ]]; then
    cp -f "$VANILLA_DIR/VintagestoryLib.dll" "$VANILLA_DIR/VintagestoryLib.vanilla.dll"
    cp -f "$VANILLA_DIR/VintagestoryAPI.dll" "$VANILLA_DIR/VintagestoryAPI.vanilla.dll"
fi
VANILLA_LIB="$VANILLA_DIR/VintagestoryLib.vanilla.dll"
if [[ ! -f "$VANILLA_LIB" ]]; then
    echo "Error: pristine vanilla VintagestoryLib.vanilla.dll not found in $VANILLA_DIR. Delete the matching .vanilla cache and re-run packaging." >&2
    exit 1
fi
dotnet run --project "$REPO_ROOT/Optimum.Patcher" -c Release -- "$VANILLA_LIB" "$LIB_OUT/VintagestoryLib.dll" "$PATCHED_LIB"

# 2b. Patch VintagestoryAPI.dll (adds version label, chisel LOD hooks, etc.)
if [[ ! -f "$VANILLA_DIR/VintagestoryAPI.vanilla.dll" ]]; then
    cp -f "$VANILLA_DIR/VintagestoryAPI.dll" "$VANILLA_DIR/VintagestoryAPI.vanilla.dll"
fi
VANILLA_API="$VANILLA_DIR/VintagestoryAPI.vanilla.dll"
PATCHED_API="$LIB_OUT/VintagestoryAPI-patched.dll"
if [[ ! -f "$VANILLA_API" ]]; then
    echo "Error: vanilla VintagestoryAPI.dll not found in $VANILLA_DIR." >&2
    exit 1
fi
dotnet run --project "$REPO_ROOT/Optimum.Patcher" -c Release -- --api "$VANILLA_API" "$MOD_OUT/Optimum.Api.Contracts.dll" "$PATCHED_API"

# ============================================================================
# 3. Optimum release version
# ============================================================================

OPT_VER="$(tr -d '[:space:]' < "$REPO_ROOT/VERSION")"
if [[ -z "$OPT_VER" ]]; then
    echo "Error: VERSION contains no release version." >&2
    exit 1
fi

NAME="Optimum-v${OPT_VER}-linux-x64"
STAGE_DIR="$OUTPUT_DIR/$NAME"

# ============================================================================
# 4. Fresh copy of the vanilla install
# ============================================================================

echo "Staging $STAGE_DIR"
rm -rf "$STAGE_DIR"
cp -a "$VANILLA_DIR" "$STAGE_DIR"

# Fix fontconfig ambiguous-path warning on the vanilla fonts.conf.
if [[ -f "$STAGE_DIR/fonts.conf" ]]; then
    sed -i 's|<dir>assets/game/fonts</dir>|<dir prefix="cwd">assets/game/fonts</dir>|' "$STAGE_DIR/fonts.conf"
fi

# ============================================================================
# 5. Overlay optimized DLLs (platform-agnostic IL)
# ============================================================================

cp -f "$BUILD_OUT/Vintagestory.dll" "$STAGE_DIR/"
cp -f "$BUILD_OUT/Vintagestory.runtimeconfig.json" "$STAGE_DIR/Vintagestory.runtimeconfig.json"
cp -f "$PATCHED_LIB" "$STAGE_DIR/VintagestoryLib.dll"
cp -f "$PATCHED_API" "$STAGE_DIR/VintagestoryAPI.dll"
cp -f "$MOD_OUT/Optimum.Api.Contracts.dll" "$STAGE_DIR/"
cp -f "$MOD_OUT/Optimum.GameContent.dll" "$STAGE_DIR/"
cp -f "$MOD_OUT/cairo-sharp.dll" "$STAGE_DIR/Lib/"
cp -f "$MOD_OUT/cairo-sharp.dll" "$STAGE_DIR/Lib/CairoSharp.dll"

stage_cairo_native_shim() {
    local repo_root="$1"
    local stage_dir="$2"
    local shim_dir="$repo_root/tools/cairo-native-shim"
    local shim_lib="$shim_dir/libcairo.so.2"
    local shim_cc=""

    if [[ -f "$shim_dir/Makefile" ]]; then
        if [[ -n "${CC:-}" ]] && command -v "$CC" >/dev/null 2>&1; then
            shim_cc="$CC"
        elif command -v gcc >/dev/null 2>&1; then
            shim_cc="gcc"
        elif command -v cc >/dev/null 2>&1; then
            shim_cc="cc"
        elif command -v clang >/dev/null 2>&1; then
            shim_cc="clang"
        fi

        if command -v make >/dev/null 2>&1 && [[ -n "$shim_cc" ]]; then
            make -C "$shim_dir" CC="$shim_cc" all
        elif [[ ! -f "$shim_lib" ]]; then
            echo "Note: skipping optional native Cairo shim build (make or C compiler not available)."
        fi
    fi

    if [[ -f "$shim_lib" ]]; then
        cp -f "$shim_lib" "$stage_dir/Lib/"
        (cd "$stage_dir/Lib" && ln -sf libcairo.so.2 libcairo.so && ln -sf libcairo.so.2 libcairo.so.2.11804.4)
    fi
}

# 5aa. Overlay drop-in native Cairo shim (libcairo.so.2) if available
stage_cairo_native_shim "$REPO_ROOT" "$STAGE_DIR"

# 5a. Set up runtime donors for the launcher.
# The launcher patches assemblies at first run and needs donor DLLs in .optimum/donors/.
# It also needs the vanilla mod DLLs in .optimum/vanilla/Mods/ as baselines.
DONOR_DIR="$STAGE_DIR/.optimum/donors"
VANILLA_MOD_DIR="$STAGE_DIR/.optimum/vanilla/Mods"
mkdir -p "$DONOR_DIR" "$VANILLA_MOD_DIR"

cp -f "$LIB_OUT/VintagestoryLib.dll" "$DONOR_DIR/VintagestoryLib.Donor.dll"
cp -f "$MOD_OUT/Optimum.Api.Contracts.dll" "$DONOR_DIR/VintagestoryAPI.Contracts.dll"
cp -f "$MOD_OUT/cairo-sharp.dll" "$DONOR_DIR/cairo-sharp.dll"
# Vanilla mods as baseline for mod patching, copied from the pristine client.
cp -f "$VANILLA_DIR/Mods/VSEssentials.dll" "$VANILLA_MOD_DIR/"
cp -f "$VANILLA_DIR/Mods/VSSurvivalMod.dll" "$VANILLA_MOD_DIR/"
# Ship the official mods with the runtime patches applied, the same patches the Windows
# launcher applies at first run, and stage the runtime donors next to the other donors.
bash "$REPO_ROOT/scripts/patch-runtime-mods.sh" --verify-official "$STAGE_DIR/Mods" "$DONOR_DIR"
# The Cairo wrapper is rebuilt with Optimum's Skia recorder. Keep the Linux shell package aligned
# with the PowerShell package and ship the patched assembly required by the recorder.

# 5b. Overlay optimized shaders.
SHADER_SRC="$REPO_ROOT/sources/shaders"
SHADER_DST="$STAGE_DIR/assets/game/shaders"
if [[ -d "$SHADER_SRC" ]]; then
    find "$SHADER_SRC" -maxdepth 1 -type f -exec cp -f {} "$SHADER_DST/" \;
fi

# 5c. Ship compatibility patches in their own Vintage Story asset domains.
COMPAT_ASSET_SRC="$REPO_ROOT/sources/assets"
if [[ -d "$COMPAT_ASSET_SRC" ]]; then
    cp -a "$COMPAT_ASSET_SRC/." "$STAGE_DIR/assets/"
fi

# 5c-2. Ship bundled Optimum client-side content mod (UserFeedback integration).
OPTIMUM_MOD_SRC="$REPO_ROOT/sources/mods/optimum"
if [[ -d "$OPTIMUM_MOD_SRC" ]]; then
    rm -rf "$STAGE_DIR/Mods/optimum"
    mkdir -p "$STAGE_DIR/Mods/optimum"
    cp -a "$OPTIMUM_MOD_SRC/." "$STAGE_DIR/Mods/optimum/"
fi

# 5d. Merge translation strings.
LANG_SRC="$REPO_ROOT/sources/lang"
LANG_DST="$STAGE_DIR/assets/game/lang"
if [[ -d "$LANG_SRC" ]]; then
    for src_file in "$LANG_SRC"/*.json; do
        [[ -f "$src_file" ]] || continue
        dst_file="$LANG_DST/$(basename "$src_file")"
        [[ -f "$dst_file" ]] || continue
        # Read with utf-8-sig (strips BOM if present; vanilla lang files have one).
        # Write with utf-8 (no BOM on output). Python's default encoding is the
        # locale's preferred encoding (ASCII on a minimal/C-locale system),
        # which would mangle non-ASCII characters.
        python3 -c "
import json, sys
with open(sys.argv[1], encoding='utf-8-sig') as f: src = json.load(f)
with open(sys.argv[2], encoding='utf-8-sig') as f: dst = json.load(f)
dst.update(src)
with open(sys.argv[2], 'w', encoding='utf-8') as f: json.dump(dst, f, ensure_ascii=False, indent='\t'); f.write('\n')
" "$src_file" "$dst_file"
    done
fi

# ============================================================================
# Validate the staged assets: zero-byte or truncated files from a bad
# vanilla extraction surface in-game as opaque GL crashes ("blur.vsh ...
# unexpected \$end at <EOF>"). Fail the package instead.
EMPTY_ASSETS=$(find "$STAGE_DIR/assets" -type f -size 0 ! -name 'version-*.txt' || true)
if [[ -n "$EMPTY_ASSETS" ]]; then
    echo "Error: staged assets contain zero-byte file(s); the vanilla extraction is corrupt:" >&2
    echo "$EMPTY_ASSETS" >&2
    exit 1
fi
BAD_SHADERS=""
while IFS= read -r -d '' f; do
    grep -q 'void[[:space:]]*main' "$f" || BAD_SHADERS="$BAD_SHADERS $f"
done < <(find "$SHADER_DST" -maxdepth 1 -type f \( -name '*.vsh' -o -name '*.fsh' -o -name '*.gsh' \) -print0)
if [[ -n "$BAD_SHADERS" ]]; then
    echo "Error: staged shader(s) truncated or corrupt (no 'void main'):$BAD_SHADERS" >&2
    exit 1
fi

# 6. Rebrand: rename launcher, repoint run.sh, swap icon, brand .desktop
# ============================================================================

# Keep the vanilla-named binary too: managers like StoryForge hardcode
# 'vintagestory' when launching the game, and both names load the same
# patched Vintagestory.dll through the embedded entry name, so either
# entrypoint runs Optimum.
if [[ -f "$STAGE_DIR/Vintagestory" ]]; then
    cp -f "$STAGE_DIR/Vintagestory" "$STAGE_DIR/Optimum"
    chmod +x "$STAGE_DIR/Vintagestory" "$STAGE_DIR/Optimum"
else
    echo "Warning: launcher 'Vintagestory' not found in archive." >&2
fi

# Rewrite run.sh to launch ./Optimum with URI validation and -i translation.
if [[ -f "$STAGE_DIR/run.sh" ]]; then
    cat > "$STAGE_DIR/run.sh" <<'RUNSH'
#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(dirname "$(realpath "${BASH_SOURCE[0]}")")"
export FONTCONFIG_FILE="$SCRIPT_DIR"/fonts.conf
cd "$SCRIPT_DIR"

# try to use the more powerful/dedicated GPU if available - set this if by default it uses your integrated graphics card
# export DRI_PRIME=1

NORMALIZED_MOD_ARG=""

validate_mod_uri() {
    local raw="$1"
    if [[ "$raw" == *$'\n'* || "$raw" == *$'\r'* ]]; then
        echo "Optimum: rejecting mod install URI containing a newline." >&2
        return 1
    fi
    case "$raw" in
        [Vv][Ii][Nn][Tt][Aa][Gg][Ee][Ss][Tt][Oo][Rr][Yy][Mm][Oo][Dd][Ii][Nn][Ss][Tt][Aa][Ll][Ll]://*)
            ;;
        *)
            echo "Optimum: unsupported URI scheme (expected vintagestorymodinstall://)." >&2
            return 1
            ;;
    esac
    local spec="${raw#*:}"
    spec="${spec#//}"
    while [[ "$spec" == */ ]]; do
        spec="${spec%/}"
    done
    spec="${spec//%40/@}"
    spec="${spec//%2b/+}"
    spec="${spec//%2B/+}"
    if [[ -z "$spec" || ! "$spec" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*(@([A-Za-z0-9][A-Za-z0-9._+-]*|\*))?$ ]]; then
        echo "Optimum: malformed mod install URI." >&2
        return 1
    fi
    NORMALIZED_MOD_ARG="vintagestorymodinstall://${spec}"
}

validate_mod_arg() {
    local raw="$1"
    if [[ "$raw" == *$'\n'* || "$raw" == *$'\r'* ]]; then
        echo "Optimum: rejecting mod install argument containing a newline." >&2
        return 1
    fi
    case "$raw" in
        [Vv][Ii][Nn][Tt][Aa][Gg][Ee][Ss][Tt][Oo][Rr][Yy][Mm][Oo][Dd][Ii][Nn][Ss][Tt][Aa][Ll][Ll]:*|*://*)
            validate_mod_uri "$raw"
            return $?
            ;;
    esac
    local spec="$raw"
    while [[ "$spec" == */ ]]; do
        spec="${spec%/}"
    done
    spec="${spec//%40/@}"
    spec="${spec//%2b/+}"
    spec="${spec//%2B/+}"
    if [[ -z "$spec" || ! "$spec" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*(@([A-Za-z0-9][A-Za-z0-9._+-]*|\*))?$ ]]; then
        echo "Optimum: malformed mod install argument." >&2
        return 1
    fi
    NORMALIZED_MOD_ARG="$spec"
}

LAUNCH_ARGS=()
if [[ $# -gt 0 && "$1" != -* ]]; then
    if [[ $# -ne 1 ]]; then
        echo "Optimum: URI launch expects a single vintagestorymodinstall:// argument." >&2
        exit 2
    fi
    validate_mod_uri "$1" || exit 2
    LAUNCH_ARGS=(-i "$NORMALIZED_MOD_ARG")
else
    while [[ $# -gt 0 ]]; do
        case "$1" in
            -i|--installmod)
                if [[ $# -lt 2 ]]; then
                    echo "Optimum: $1 requires a mod identifier or vintagestorymodinstall:// URI." >&2
                    exit 2
                fi
                validate_mod_arg "$2" || exit 2
                LAUNCH_ARGS+=("$1" "$NORMALIZED_MOD_ARG")
                shift 2
                ;;
            -i=*|--installmod=*)
                validate_mod_arg "${1#*=}" || exit 2
                LAUNCH_ARGS+=("${1%%=*}" "$NORMALIZED_MOD_ARG")
                shift
                ;;
            [Vv][Ii][Nn][Tt][Aa][Gg][Ee][Ss][Tt][Oo][Rr][Yy][Mm][Oo][Dd][Ii][Nn][Ss][Tt][Aa][Ll][Ll]:*|*://*)
                validate_mod_uri "$1" || exit 2
                LAUNCH_ARGS+=(-i "$NORMALIZED_MOD_ARG")
                shift
                ;;
            *)
                LAUNCH_ARGS+=("$1")
                shift
                ;;
        esac
    done
fi

exec ./Optimum ${LAUNCH_ARGS[@]+"${LAUNCH_ARGS[@]}"}
RUNSH
    chmod +x "$STAGE_DIR/run.sh"
fi

# The .desktop entry and the window both read assets/gameicon.png.
if [[ -f "$STAGE_DIR/assets/gameicon.png" && -f "$REPO_ROOT/logo.png" ]]; then
    cp -f "$REPO_ROOT/logo.png" "$STAGE_DIR/assets/gameicon.png"
fi

# Brand the .desktop launcher entry.
if [[ -f "$STAGE_DIR/Vintagestory.desktop" ]]; then
    cat > "$STAGE_DIR/Optimum.desktop" <<'DESKTOP'
#!/usr/bin/xdg-open
[Desktop Entry]
Name=Optimum
Name[de]=Optimum
GenericName=Vintage Story optimized client
Comment=High-performance client for Vintage Story
Exec=bash run.sh %u
Terminal=false
Type=Application
StartupNotify=false
Categories=Game;
MimeType=x-scheme-handler/vintagestorymodinstall;
StartupWMClass=Optimum
Path=${INST_DIR}
Icon=${INST_DIR}/assets/gameicon.png
DESKTOP
    chmod +x "$STAGE_DIR/Optimum.desktop"
    rm -f "$STAGE_DIR/Vintagestory.desktop"
fi
rm -f "$STAGE_DIR/Vintagestory_url_mod.desktop" "$STAGE_DIR/Vintagestory_url_connect.desktop"

echo "Folder ready: $STAGE_DIR"

# ============================================================================
# 7. Package
# ============================================================================

build_appimage() {
    local appdir="$OUTPUT_DIR/${NAME}.AppDir"
    local appimage="$OUTPUT_DIR/${NAME}.AppImage"

    echo "Assembling AppDir: $appdir"
    rm -rf "$appdir"
    mkdir -p "$appdir/usr/share/optimum"

    # Move the staged game files into the AppDir
    cp -a "$STAGE_DIR"/. "$appdir/usr/share/optimum/"

    # AppRun: entry point that launches the game
    cat > "$appdir/AppRun" <<'APPRUN'
#!/usr/bin/env bash
set -euo pipefail
HERE="$(dirname "$(readlink -f "$0")")"
GAME_DIR="$HERE/usr/share/optimum"
cd "$GAME_DIR"

NORMALIZED_MOD_ARG=""

validate_mod_uri() {
    local raw="$1"
    if [[ "$raw" == *$'\n'* || "$raw" == *$'\r'* ]]; then
        echo "Optimum: rejecting mod install URI containing a newline." >&2
        return 1
    fi
    case "$raw" in
        [Vv][Ii][Nn][Tt][Aa][Gg][Ee][Ss][Tt][Oo][Rr][Yy][Mm][Oo][Dd][Ii][Nn][Ss][Tt][Aa][Ll][Ll]://*)
            ;;
        *)
            echo "Optimum: unsupported URI scheme (expected vintagestorymodinstall://)." >&2
            return 1
            ;;
    esac
    local spec="${raw#*:}"
    spec="${spec#//}"
    while [[ "$spec" == */ ]]; do
        spec="${spec%/}"
    done
    spec="${spec//%40/@}"
    spec="${spec//%2b/+}"
    spec="${spec//%2B/+}"
    if [[ -z "$spec" || ! "$spec" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*(@([A-Za-z0-9][A-Za-z0-9._+-]*|\*))?$ ]]; then
        echo "Optimum: malformed mod install URI." >&2
        return 1
    fi
    NORMALIZED_MOD_ARG="vintagestorymodinstall://${spec}"
}

validate_mod_arg() {
    local raw="$1"
    if [[ "$raw" == *$'\n'* || "$raw" == *$'\r'* ]]; then
        echo "Optimum: rejecting mod install argument containing a newline." >&2
        return 1
    fi
    case "$raw" in
        [Vv][Ii][Nn][Tt][Aa][Gg][Ee][Ss][Tt][Oo][Rr][Yy][Mm][Oo][Dd][Ii][Nn][Ss][Tt][Aa][Ll][Ll]:*|*://*)
            validate_mod_uri "$raw"
            return $?
            ;;
    esac
    local spec="$raw"
    while [[ "$spec" == */ ]]; do
        spec="${spec%/}"
    done
    spec="${spec//%40/@}"
    spec="${spec//%2b/+}"
    spec="${spec//%2B/+}"
    if [[ -z "$spec" || ! "$spec" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*(@([A-Za-z0-9][A-Za-z0-9._+-]*|\*))?$ ]]; then
        echo "Optimum: malformed mod install argument." >&2
        return 1
    fi
    NORMALIZED_MOD_ARG="$spec"
}

LAUNCH_ARGS=()
if [[ $# -gt 0 && "$1" != -* ]]; then
    if [[ $# -ne 1 ]]; then
        echo "Optimum: URI launch expects a single vintagestorymodinstall:// argument." >&2
        exit 2
    fi
    validate_mod_uri "$1" || exit 2
    LAUNCH_ARGS=(-i "$NORMALIZED_MOD_ARG")
else
    while [[ $# -gt 0 ]]; do
        case "$1" in
            -i|--installmod)
                if [[ $# -lt 2 ]]; then
                    echo "Optimum: $1 requires a mod identifier or vintagestorymodinstall:// URI." >&2
                    exit 2
                fi
                validate_mod_arg "$2" || exit 2
                LAUNCH_ARGS+=("$1" "$NORMALIZED_MOD_ARG")
                shift 2
                ;;
            -i=*|--installmod=*)
                validate_mod_arg "${1#*=}" || exit 2
                LAUNCH_ARGS+=("${1%%=*}" "$NORMALIZED_MOD_ARG")
                shift
                ;;
            [Vv][Ii][Nn][Tt][Aa][Gg][Ee][Ss][Tt][Oo][Rr][Yy][Mm][Oo][Dd][Ii][Nn][Ss][Tt][Aa][Ll][Ll]:*|*://*)
                validate_mod_uri "$1" || exit 2
                LAUNCH_ARGS+=(-i "$NORMALIZED_MOD_ARG")
                shift
                ;;
            *)
                LAUNCH_ARGS+=("$1")
                shift
                ;;
        esac
    done
fi

exec ./run.sh ${LAUNCH_ARGS[@]+"${LAUNCH_ARGS[@]}"}
APPRUN
    chmod +x "$appdir/AppRun"

    # .desktop file at AppDir root (required by appimagetool)
    cat > "$appdir/optimum.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Optimum
GenericName=Vintage Story optimized client
Comment=High-performance client for Vintage Story
Keywords=vintage;story;vs;optimum;client;
Exec=Optimum %u
Icon=optimum
Terminal=false
Categories=Game;
MimeType=x-scheme-handler/vintagestorymodinstall;
StartupWMClass=Optimum
DESKTOP

    # Icon at AppDir root (required by appimagetool: must match Icon= field)
    if [[ -f "$REPO_ROOT/logo.png" ]]; then
        cp -f "$REPO_ROOT/logo.png" "$appdir/optimum.png"
    elif [[ -f "$appdir/usr/share/optimum/assets/gameicon.png" ]]; then
        cp -f "$appdir/usr/share/optimum/assets/gameicon.png" "$appdir/optimum.png"
    fi

    # Also place icon in standard hicolor path for desktop integration
    mkdir -p "$appdir/usr/share/icons/hicolor/256x256/apps"
    if [[ -f "$appdir/optimum.png" ]]; then
        cp -f "$appdir/optimum.png" "$appdir/usr/share/icons/hicolor/256x256/apps/optimum.png"
    fi

    # Build the AppImage
    echo "Running appimagetool..."
    rm -f "$appimage"

    # appimagetool needs ARCH set for the output filename
    ARCH=x86_64 "$APPIMAGETOOL_PATH" --no-appstream "$appdir" "$appimage" 2>&1 | tail -5

    # Clean up AppDir (the .AppImage is self-contained)
    rm -rf "$appdir"

    if [[ -f "$appimage" ]]; then
        chmod +x "$appimage"
        local size
        size=$(du -m "$appimage" | cut -f1)
        echo "Done: $appimage (${size}MB)"
    else
        echo "Error: appimagetool failed to produce $appimage" >&2
        exit 1
    fi
}

case "$FORMAT" in
    none)
        echo "Skipping archive (--format none): $STAGE_DIR"
        ;;
    zip)
        OUT="$OUTPUT_DIR/${NAME}.zip"
        rm -f "$OUT"
        (cd "$OUTPUT_DIR" && zip -qr "$NAME.zip" "$NAME")
        SIZE=$(du -m "$OUT" | cut -f1)
        echo "Done: $OUT (${SIZE}MB)"
        ;;
    appimage)
        build_appimage
        ;;
    *)
        OUT="$OUTPUT_DIR/${NAME}.tar.gz"
        rm -f "$OUT"
        tar -czf "$OUT" -C "$OUTPUT_DIR" "$NAME"
        SIZE=$(du -m "$OUT" | cut -f1)
        echo "Done: $OUT (${SIZE}MB)"
        ;;
esac
