<#
.SYNOPSIS
Builds a ready-to-run Optimum package for Linux (x64). Downloads the official
Vintage Story Linux client, overlays the optimized DLLs, renames the launcher
to Optimum, and packages it as tar.gz (default) or zip.
Requires a successful build first (dotnet build VintageStory.slnx -c Release).

Run this on Linux or WSL when possible. Repacking on Windows can drop the unix
executable bit on the Optimum launcher; extract-then-`chmod +x Optimum` fixes it.

.PARAMETER OutputDir
Where to write the package. Default: repo root.

.PARAMETER Format
Archive format: targz (default), zip, or none. Use none to stop after the
staged folder and skip the archive.

.PARAMETER Version
Vintage Story version. Default: 1.23.0-rc.1.

.PARAMETER ClientArchive
Path to an existing linux client tar.gz. If omitted, downloads from the CDN.

.EXAMPLE
pwsh ./scripts/package-linux.ps1
pwsh ./scripts/package-linux.ps1 -Format zip -OutputDir /mnt/d/Downloads
#>

[CmdletBinding()]
param(
    [string]$OutputDir,
    [ValidateSet('targz', 'zip', 'none')]
    [string]$Format = 'targz',
    [string]$Version,
    [string]$ClientArchive
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

# Resolve VS version from forks.json if not passed explicitly.
if (-not $Version) {
    $forksFile = Join-Path $repoRoot 'forks.json'
    if (Test-Path $forksFile) { $Version = (Get-Content $forksFile -Raw | ConvertFrom-Json).vintageStoryVersion }
    else { $Version = '1.23.0-rc.1' }
}
. "$PSScriptRoot/_hostcaps.ps1"
. "$PSScriptRoot/_exec.ps1"
Push-Location $repoRoot
try {
    Show-HostCaps -Only 'linux-x64' | Out-Null
    $buildOut = Join-Path $repoRoot 'build/Vintagestory/bin/Release/net10.0'
    $libOut   = Join-Path $repoRoot 'build/VintagestoryLib/bin/Release/net10.0'
    $modOut   = Join-Path $repoRoot 'bin/Release/net10.0'
    if (-not (Test-Path (Join-Path $libOut 'VintagestoryLib.dll'))) {
        throw "Build output not found. Run: dotnet build VintageStory.slnx -c Release"
    }

    # 1. Acquire the official Linux client archive.
    $zipCache = Join-Path $repoRoot '.vanilla/archives'
    New-Item -ItemType Directory -Force -Path $zipCache | Out-Null
    if (-not $ClientArchive) {
        $ClientArchive = Join-Path $zipCache "vs_client_linux-x64_$Version.tar.gz"
    }
    if (-not (Test-Path $ClientArchive)) {
        $url = "https://cdn.vintagestory.at/gamefiles/stable/vs_client_linux-x64_$Version.tar.gz"
        Write-Host "Downloading $url"
        $partial = "$ClientArchive.partial"
        Invoke-NativeStep { curl -L --fail --retry 5 --retry-delay 2 --retry-connrefused -C - -o $partial $url }
        if ($LASTEXITCODE -ne 0) {
            Remove-Item -Force -ErrorAction SilentlyContinue $partial
            throw "Download failed: $url"
        }
        Move-Item -Force $partial $ClientArchive
    } else {
        Write-Host "Using cached $ClientArchive"
    }

    # 2. Extract the base install (vintagestory/) once.
    $baseRoot   = Join-Path $repoRoot '.vanilla/linux-x64'
    $vanillaDir = Join-Path $baseRoot 'vintagestory'
    $extractedFresh = $false
    if (-not (Test-Path $vanillaDir)) {
        New-Item -ItemType Directory -Force -Path $baseRoot | Out-Null
        Write-Host "Extracting to $baseRoot"
        Invoke-NativeStep { tar -xzf $ClientArchive -C $baseRoot }
        if ($LASTEXITCODE -ne 0) { throw "tar extraction failed on $ClientArchive" }
        $extractedFresh = $true
    }
    if (-not (Test-Path $vanillaDir)) { throw "Extraction failed: $vanillaDir not found" }
    if ($extractedFresh) {
        Copy-Item -Force (Join-Path $vanillaDir 'VintagestoryLib.dll') (Join-Path $vanillaDir 'VintagestoryLib.vanilla.dll')
    }
    $patchedLib = Join-Path $libOut 'VintagestoryLib-patched.dll'
    $vanillaLib = Join-Path $vanillaDir 'VintagestoryLib.vanilla.dll'
    if (-not (Test-Path $vanillaLib)) {
        throw "Pristine vanilla VintagestoryLib.vanilla.dll not found in $vanillaDir. Delete the matching .vanilla cache and re-run packaging."
    }
    Invoke-NativeStep { dotnet run --project (Join-Path $repoRoot 'Optimum.Patcher') -c Release -- $vanillaLib (Join-Path $libOut 'VintagestoryLib.dll') $patchedLib }
    if ($LASTEXITCODE -ne 0) { throw "Optimum.Patcher failed (exit code $LASTEXITCODE)." }

    # 2b. Patch VintagestoryAPI.dll (adds version label, chisel LOD hooks, etc.)
    $vanillaApi = Join-Path $vanillaDir 'VintagestoryAPI.vanilla.dll'
    if (-not (Test-Path $vanillaApi)) {
        Copy-Item -Force (Join-Path $vanillaDir 'VintagestoryAPI.dll') $vanillaApi
    }
    $patchedApi = Join-Path $libOut 'VintagestoryAPI-patched.dll'
    Invoke-NativeStep { dotnet run --project (Join-Path $repoRoot 'Optimum.Patcher') -c Release -- --api $vanillaApi (Join-Path $modOut 'Optimum.Api.Contracts.dll') $patchedApi }
    if ($LASTEXITCODE -ne 0) { throw "Optimum.Patcher --api failed (exit code $LASTEXITCODE)." }

    # 3. Optimum release version.
    $optVer = (Get-Content (Join-Path $repoRoot 'VERSION') -Raw).Trim()

    if (-not $OutputDir) { $OutputDir = $repoRoot }
    $name     = "Optimum-v$optVer-linux-x64"
    $stageDir = Join-Path $OutputDir $name

    # 4. Fresh copy of the vanilla install.
    Write-Host "Staging $stageDir"
    if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
    Copy-Item -Recurse -Force $vanillaDir $stageDir

    # 5. Overlay optimized DLLs (platform-agnostic IL).
    Copy-Item -Force (Join-Path $buildOut 'Vintagestory.dll')    $stageDir
    Copy-Item -Force (Join-Path $buildOut 'Vintagestory.runtimeconfig.json') $stageDir
    Copy-Item -Force $patchedLib (Join-Path $stageDir 'VintagestoryLib.dll')
    Copy-Item -Force $patchedApi (Join-Path $stageDir 'VintagestoryAPI.dll')
    Copy-Item -Force (Join-Path $modOut 'Optimum.Api.Contracts.dll') $stageDir
    Copy-Item -Force (Join-Path $modOut 'Optimum.GameContent.dll') $stageDir
    Copy-Item -Force (Join-Path $modOut 'cairo-sharp.dll') (Join-Path $stageDir 'Lib')
    Copy-Item -Force (Join-Path $modOut 'cairo-sharp.dll') (Join-Path $stageDir 'Lib/CairoSharp.dll')
    $nativeShim = Join-Path $repoRoot 'tools/cairo-native-shim/libcairo.so.2'
    if (Test-Path $nativeShim) {
        Copy-Item -Force $nativeShim (Join-Path $stageDir 'Lib')
    }

    # 5a. Set up runtime donors for the launcher, with the pristine client mods as baselines.
    $donorDir = Join-Path $stageDir '.optimum/donors'
    $vanillaModDir = Join-Path $stageDir '.optimum/vanilla/Mods'
    New-Item -ItemType Directory -Force -Path $donorDir, $vanillaModDir | Out-Null
    Copy-Item -Force (Join-Path $libOut 'VintagestoryLib.dll') (Join-Path $donorDir 'VintagestoryLib.Donor.dll')
    Copy-Item -Force (Join-Path $modOut 'Optimum.Api.Contracts.dll') (Join-Path $donorDir 'VintagestoryAPI.Contracts.dll')
    Copy-Item -Force (Join-Path $modOut 'cairo-sharp.dll') (Join-Path $donorDir 'cairo-sharp.dll')
    Copy-Item -Force (Join-Path $vanillaDir 'Mods/VSEssentials.dll') $vanillaModDir
    Copy-Item -Force (Join-Path $vanillaDir 'Mods/VSSurvivalMod.dll') $vanillaModDir
    # Ship the official mods with the runtime patches applied, the same patches the Windows
    # launcher applies at first run, and stage the runtime donors next to the other donors.
    & (Join-Path $PSScriptRoot 'patch-runtime-mods.ps1') -VerifyOfficial -ModsDir (Join-Path $stageDir 'Mods') -DonorDir $donorDir

    # 5b. Overlay optimized shaders.
    $shaderSrc = Join-Path $repoRoot 'sources/shaders'
    $shaderDst = Join-Path $stageDir 'assets/game/shaders'
    if (Test-Path $shaderSrc) {
        Get-ChildItem $shaderSrc -File | ForEach-Object { Copy-Item -Force $_.FullName $shaderDst }
    }

    # Ship compatibility patches in their own Vintage Story asset domains.
    $compatAssetSrc = Join-Path $repoRoot 'sources/assets'
    $assetDst = Join-Path $stageDir 'assets'
    if (Test-Path $compatAssetSrc) {
        Copy-Item -Recurse -Force (Join-Path $compatAssetSrc '*') $assetDst
    }

    # Ship bundled Optimum client-side content mod (UserFeedback integration).
    $optimumModSrc = Join-Path $repoRoot 'sources/mods/optimum'
    $optimumModDst = Join-Path $stageDir 'Mods/optimum'
    if (Test-Path $optimumModSrc) {
        if (Test-Path $optimumModDst) { Remove-Item -Recurse -Force $optimumModDst }
        New-Item -ItemType Directory -Force -Path $optimumModDst | Out-Null
        Copy-Item -Recurse -Force (Join-Path $optimumModSrc '*') $optimumModDst
    }

    # Merge translation strings (text-based; vanilla JSON has case-duplicate keys that break ConvertFrom-Json).
    # Read/write explicitly as UTF-8 via .NET, not Get-Content/Set-Content:
    # on Windows PowerShell 5.1 those cmdlets default to the system codepage
    # for a BOM-less file, mangling every non-ASCII character (the degree
    # sign turned "°C" into "Â°C" in the shipped 0.2.2 build). This script
    # normally runs under pwsh (cross-platform), which defaults to UTF-8, but
    # the explicit encoding removes the PowerShell-version dependency.
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $langSrc = Join-Path $repoRoot 'sources/lang'
    $langDst = Join-Path $stageDir 'assets/game/lang'
    if (Test-Path $langSrc) {
        foreach ($srcFile in (Get-ChildItem $langSrc -Filter '*.json')) {
            $dstFile = Join-Path $langDst $srcFile.Name
            if (-not (Test-Path $dstFile)) { continue }
            $lines = [System.IO.File]::ReadAllLines($srcFile.FullName, [System.Text.Encoding]::UTF8) |
                Where-Object { $_ -match '^\s*"optimum-' }
            if ($lines.Count -eq 0) { continue }
            $dstText = [System.IO.File]::ReadAllText($dstFile, [System.Text.Encoding]::UTF8)
            $dstText = $dstText.TrimEnd()
            if ($dstText.EndsWith('}')) {
                $dstText = $dstText.Substring(0, $dstText.Length - 1).TrimEnd()
                if (-not $dstText.EndsWith(',')) { $dstText += ',' }
                $dstText += "`r`n" + ($lines -join "`r`n") + "`r`n}"
            }
            [System.IO.File]::WriteAllText($dstFile, $dstText, $utf8NoBom)
        }
    }

    # Validate the staged assets: zero-byte or truncated files from a bad
    # vanilla extraction surface in-game as opaque GL crashes ("blur.vsh ...
    # unexpected $end at <EOF>"). Fail the package instead.
    $stageAssets = Join-Path $stageDir 'assets'
    $zeroByte = @(Get-ChildItem -Path $stageAssets -Recurse -File |
        Where-Object { $_.Length -eq 0 -and $_.Name -notlike 'version-*.txt' })
    if ($zeroByte.Count -gt 0) {
        $names = ($zeroByte | Select-Object -First 10 | ForEach-Object { $_.FullName }) -join "`n  "
        throw "Staged assets contain $($zeroByte.Count) zero-byte file(s); the vanilla extraction is corrupt. Delete '$vanillaDir' and re-run.`n  $names"
    }
    $badShaders = @(Get-ChildItem -Path $shaderDst -File |
        Where-Object { $_.Extension -in '.vsh', '.fsh', '.gsh' } |
        Where-Object { (Get-Content $_.FullName -Raw) -notmatch 'void\s+main' })
    if ($badShaders.Count -gt 0) {
        $names = ($badShaders | ForEach-Object { $_.Name }) -join ', '
        throw "Staged shader(s) truncated or corrupt (no 'void main'): $names. Delete '$vanillaDir' and re-run."
    }

    # 6. Rebrand: rename launcher, repoint run.sh, swap the icon, brand .desktop.
    $exe = Join-Path $stageDir 'Vintagestory'
    if (Test-Path $exe) {
        Rename-Item -Path $exe -NewName 'Optimum' -Force
        if (Get-Command chmod -ErrorAction SilentlyContinue) {
            chmod +x (Join-Path $stageDir 'Optimum')
        }
    } else {
        Write-Warning "Launcher 'Vintagestory' not found in archive."
    }
    # Rewrite run.sh to launch ./Optimum with URI validation and -i translation.
    $runsh = Join-Path $stageDir 'run.sh'
    if (Test-Path $runsh) {
        $runshContent = @'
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
'@ -replace "`r`n", "`n"
        [System.IO.File]::WriteAllText($runsh, $runshContent + "`n")
        if (Get-Command chmod -ErrorAction SilentlyContinue) {
            chmod +x $runsh
        }
    }
    # The .desktop entry and the window both read assets/gameicon.png.
    $gameicon = Join-Path $stageDir 'assets/gameicon.png'
    if (Test-Path $gameicon) { Copy-Item -Force (Join-Path $repoRoot 'logo.png') $gameicon }
    # Brand the .desktop launcher entry.
    $desktop = Join-Path $stageDir 'Vintagestory.desktop'
    if (Test-Path $desktop) {
        $desktopContent = @'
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
'@ -replace "`r`n", "`n"
        $optimumDesktop = Join-Path $stageDir 'Optimum.desktop'
        [System.IO.File]::WriteAllText($optimumDesktop, $desktopContent + "`n")
        if (Get-Command chmod -ErrorAction SilentlyContinue) {
            chmod +x $optimumDesktop
        }
        Remove-Item -Force $desktop
    }
    foreach ($urlDesktop in @('Vintagestory_url_mod.desktop', 'Vintagestory_url_connect.desktop')) {
        $urlPath = Join-Path $stageDir $urlDesktop
        if (Test-Path $urlPath) { Remove-Item -Force $urlPath }
    }

    Write-Host "Folder ready: $stageDir" -ForegroundColor Green

    # 7. Package.
    if ($Format -eq 'none') {
        Write-Host "Skipping archive (-Format none): $stageDir" -ForegroundColor Green
    } else {
        if ($Format -eq 'zip') {
            $out = Join-Path $OutputDir "$name.zip"
            if (Test-Path $out) { Remove-Item -Force $out }
            Compress-Archive -Path $stageDir -DestinationPath $out -CompressionLevel Optimal
        } else {
            $out = Join-Path $OutputDir "$name.tar.gz"
            if (Test-Path $out) { Remove-Item -Force $out }
            Invoke-NativeStep { tar -czf $out -C $OutputDir $name }
            if ($LASTEXITCODE -ne 0) { throw "tar packaging failed for $out" }
        }
        $size = [math]::Round((Get-Item $out).Length / 1MB)
        Write-Host "Done: $out (${size}MB)" -ForegroundColor Green
    }
} finally {
    Pop-Location
}
