<#
.SYNOPSIS
Assembles a ready-to-run Optimum folder (full game plus optimized DLLs).
Requires a successful build first (dotnet build VintageStory.slnx -c Release).

.PARAMETER OutputDir
Where to create the output folder (and zip). Default: repo root.

.PARAMETER Zip
Also compress the folder into Optimum-v<version>-win-x64.zip.

.PARAMETER VanillaDir
Path to an existing Vintage Story Windows installation. When omitted, the
script uses the shared .vanilla/win-x64/vintagestory cache on Windows. On
non-Windows hosts, automatic packaging uses the separate
.vanilla/win-x64/package-client cache so the bootstrap/decompile cache remains
available to make run and make patch-il.

.PARAMETER ClientArchive
Path to an official Vintage Story Windows installer. On non-Windows hosts,
the default is .vanilla/archives/vs_install_win-x64_<version>.exe; a missing
archive is downloaded and extracted with innoextract >= 1.11. A matching
package-client cache avoids the extractor. Windows hosts continue to use a
native installation or -VanillaDir.

.EXAMPLE
.\scripts\package.ps1 -VanillaDir C:\Games\VintageStory
.\scripts\package.ps1 -VanillaDir C:\Games\VintageStory -Zip
.\scripts\package.ps1 -VanillaDir C:\Games\VintageStory -OutputDir D:\releases -Zip
pwsh ./scripts/package.ps1 -ClientArchive /tmp/vs_install_win-x64_1.22.8.exe -Zip
#>

[CmdletBinding()]
param(
    [string]$OutputDir,
    [switch]$Zip,
    [string]$Version,
    [string]$VanillaDir,
    [string]$ClientArchive
)

$ErrorActionPreference = 'Stop'
# Emit UTF-8 on redirected stdout/stderr so non-English Windows PowerShell 5.1
# locales (such as CP866) do not garble diagnostics read as UTF-8 by the installer.
$utf8NoBomOutput = New-Object System.Text.UTF8Encoding($false)
$OutputEncoding = $utf8NoBomOutput
try {
    [Console]::OutputEncoding = $utf8NoBomOutput
} catch {
    try {
        $utf8Out = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), $utf8NoBomOutput)
        $utf8Out.AutoFlush = $true
        [Console]::SetOut($utf8Out)
        $utf8Err = New-Object System.IO.StreamWriter([Console]::OpenStandardError(), $utf8NoBomOutput)
        $utf8Err.AutoFlush = $true
        [Console]::SetError($utf8Err)
    } catch { }
}
$repoRoot = Split-Path -Parent $PSScriptRoot

# Resolve VS version from forks.json if not passed explicitly.
if (-not $Version) {
    $forksFile = Join-Path $repoRoot 'forks.json'
    if (Test-Path $forksFile) { $Version = (Get-Content $forksFile -Raw | ConvertFrom-Json).vintageStoryVersion }
    else { $Version = '1.23.0-rc.1' }
}
. "$PSScriptRoot/_hostcaps.ps1"
. "$PSScriptRoot/_exec.ps1"

# Verify the staged package preserves pristine vanilla core assemblies and omits stray Lib-owned DLLs.
function Test-StagedVanillaIntegrity {
    param(
        [Parameter(Mandatory = $true)][string]$StageDir,
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [string]$GameVersion
    )

    foreach ($strayDll in @('OpenTK.Audio.OpenAL.dll', 'cairo-sharp.dll', 'CairoSharp.dll')) {
        $strayPath = Join-Path $StageDir $strayDll
        if (Test-Path $strayPath) {
            throw "Staged root contains stray assembly '$strayDll' that belongs in Lib/. Remove it from Optimum.Launcher output before packaging."
        }
    }

    $forksPath = Join-Path $RepoRoot 'forks.json'
    if (-not (Test-Path $forksPath)) { return }

    $forks = Get-Content -LiteralPath $forksPath -Raw | ConvertFrom-Json
    if (-not $GameVersion) { $GameVersion = [string]$forks.vintageStoryVersion }
    if (-not $GameVersion -or -not $forks.vintageStoryPins) { return }

    $versionPins = $forks.vintageStoryPins.PSObject.Properties[$GameVersion]
    if (-not $versionPins -or -not $versionPins.Value.extractedFiles) { return }

    $extracted = $versionPins.Value.extractedFiles
    $checks = @(
        @{ File = 'VintagestoryAPI.dll'; PinKey = 'VintagestoryAPI.dll' },
        @{ File = 'VintagestoryLib.dll'; PinKey = 'VintagestoryLib.vanilla.dll' }
    )
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        foreach ($check in $checks) {
            $pinProp = $extracted.PSObject.Properties[$check.PinKey]
            if (-not $pinProp -or -not $pinProp.Value) { continue }
            $expectedHash = ([string]$pinProp.Value).ToLowerInvariant()
            $stagedPath = Join-Path $StageDir $check.File
            if (-not (Test-Path $stagedPath)) {
                throw "Required vanilla assembly missing from staged package: $($check.File)"
            }
            $stream = [System.IO.File]::OpenRead($stagedPath)
            try {
                $actualHash = ([System.BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '').ToLowerInvariant()
            } finally {
                $stream.Dispose()
            }
            if ($actualHash -ne $expectedHash) {
                throw "Staged $($check.File) does not match official Vintage Story $GameVersion (SHA-256 $actualHash, expected $expectedHash). The packaging step must keep the pristine vanilla binary intact."
            }
        }
    } finally {
        $sha.Dispose()
    }
}

# Ensure DOTNET_ROOT and PATH point to the SDK candidate so dotnet build and
# prepare-runtime-donors can run even when dotnet was installed without adding it to PATH.
function Test-DotNetResolvesGlobalJson([string]$DotnetExe, [string]$Repo) {
    if (-not (Test-Path $DotnetExe)) { return $false }
    $dotnetDir = Split-Path -Parent $DotnetExe
    $oldDotnetRoot = $env:DOTNET_ROOT
    try {
        $env:DOTNET_ROOT = $dotnetDir
        $prevLocation = Get-Location
        try {
            Set-Location $Repo
            $versionOutput = & $DotnetExe --version 2>$null
            if ($LASTEXITCODE -eq 0 -and $versionOutput) {
                return $true
            }
        } finally {
            Set-Location $prevLocation
        }
        $sdks = & $DotnetExe --list-sdks 2>$null
        $globalJsonPath = Join-Path $Repo 'global.json'
        $requiredMajor = '10'
        if (Test-Path $globalJsonPath) {
            try {
                $gj = Get-Content -LiteralPath $globalJsonPath -Raw | ConvertFrom-Json
                if ($gj.sdk.version -match '^(\d+)\.') {
                    $requiredMajor = $Matches[1]
                }
            } catch {}
        }
        return ($sdks -match "(?m)^$requiredMajor\.")
    } finally {
        $env:DOTNET_ROOT = $oldDotnetRoot
    }
}

$profileRoot = if ($env:USERPROFILE) { $env:USERPROFILE } else { $env:HOME }
$dotnetCandidates = @()
$onPathDotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($onPathDotnet) { $dotnetCandidates += $onPathDotnet.Source }
$dotnetCandidates += (Join-Path $profileRoot '.dotnet/dotnet.exe')
$dotnetCandidates += (Join-Path $profileRoot '.dotnet/dotnet')
if ($env:ProgramFiles) { $dotnetCandidates += (Join-Path $env:ProgramFiles 'dotnet/dotnet.exe') }
if ($env:LOCALAPPDATA) {
    $dotnetCandidates += (Join-Path $env:LOCALAPPDATA 'Microsoft/dotnet/dotnet.exe')
    $dotnetCandidates += (Join-Path $env:LOCALAPPDATA 'Programs/dotnet/dotnet.exe')
}
$resolvedDotnetExe = $null
foreach ($cand in $dotnetCandidates) {
    if ((Test-Path $cand) -and (Test-DotNetResolvesGlobalJson $cand $repoRoot)) {
        $resolvedDotnetExe = $cand
        break
    }
}
if ($resolvedDotnetExe) {
    $resolvedDotnetDir = Split-Path -Parent $resolvedDotnetExe
    $env:DOTNET_ROOT = $resolvedDotnetDir
    $toolsDir = Join-Path $profileRoot '.dotnet/tools'
    $sep = [System.IO.Path]::PathSeparator
    $env:PATH = "$resolvedDotnetDir$sep$toolsDir$sep$env:PATH"
}

function Test-WindowsHost {
    ($env:OS -eq 'Windows_NT') -or (($null -ne $IsWindows) -and $IsWindows)
}

function Get-WindowsClientVersion {
    param([string]$ClientDir)
    $assetsDir = Join-Path $ClientDir 'assets'
    $marker = Get-ChildItem -Path $assetsDir -Filter 'version-*.txt' -File -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($marker -and $marker.BaseName -match '^version-(.+)$') { return $Matches[1] }
    return $null
}

# Resolve a local Windows vanilla install or populate the cross-platform cache
# from the official installer. Native Windows keeps using the caller's local
# installation; only non-Windows hosts need innoextract.
function Resolve-WindowsVanilla {
    param(
        [string]$RepoRoot,
        [string]$RequestedVersion,
        [string]$InstallerPath
    )
    $winRoot = Join-Path $RepoRoot '.vanilla/win-x64'
    $winDir = Join-Path $winRoot 'vintagestory'
    if (Test-WindowsHost) {
        $cachedVersion = Get-WindowsClientVersion -ClientDir $winDir
        if ((Test-Path (Join-Path $winDir 'Vintagestory.exe')) -and $cachedVersion -eq $RequestedVersion) {
            return $winDir
        }

        if (Test-Path (Join-Path $winDir 'Vintagestory.exe')) {
            $reported = if ($cachedVersion) { $cachedVersion } else { 'unknown' }
            throw "Cached Windows client at $winDir is version $reported, requested $RequestedVersion. Pass -VanillaDir with the correct installation or refresh the cache."
        }
        throw 'Vintage Story installation not found. Pass -VanillaDir with the folder that contains Vintagestory.exe.'
    }

    # Never replace the shared bootstrap/decompile cache. It is also the donor
    # used by make run and make patch-il. An off-platform package gets its own
    # extracted client cache instead.
    $cacheDir = Join-Path $winRoot 'package-client'
    $packageCachedVersion = Get-WindowsClientVersion -ClientDir $cacheDir
    if ((Test-Path (Join-Path $cacheDir 'Vintagestory.exe')) -and $packageCachedVersion -eq $RequestedVersion) {
        return $cacheDir
    }

    $innoVersion = Get-InnoextractVersion
    if (-not $innoVersion -or $innoVersion -lt [Version]'1.11') {
        $detected = if ($innoVersion) { "detected $innoVersion" } else { 'not found' }
        throw "Off-platform Windows packaging requires innoextract >= 1.11 ($detected). Install a current release from https://github.com/crazy-max/innoextract/releases."
    }

    $cacheParent = Split-Path -Parent $cacheDir
    $archiveCache = Join-Path $RepoRoot '.vanilla/archives'
    New-Item -ItemType Directory -Force -Path $archiveCache | Out-Null
    New-Item -ItemType Directory -Force -Path $cacheParent | Out-Null
    if (-not $InstallerPath) {
        $InstallerPath = Join-Path $archiveCache "vs_install_win-x64_$RequestedVersion.exe"
    } else {
        $InstallerPath = [IO.Path]::GetFullPath($InstallerPath)
    }

    if (-not (Test-Path $InstallerPath)) {
        $url = "https://cdn.vintagestory.at/gamefiles/stable/vs_install_win-x64_$RequestedVersion.exe"
        Write-Host "Downloading $url (~570MB)"
        $partial = "$InstallerPath.partial"
        Remove-Item -Force -ErrorAction SilentlyContinue $partial
        Invoke-NativeStep { curl.exe -L --fail --retry 5 --retry-delay 2 --retry-connrefused -C - --progress-bar -o $partial $url }
        if ($LASTEXITCODE -ne 0) {
            Remove-Item -Force -ErrorAction SilentlyContinue $partial
            throw "Download failed: $url"
        }
        if (-not (Test-Path $partial) -or (Get-Item $partial).Length -eq 0) {
            Remove-Item -Force -ErrorAction SilentlyContinue $partial
            throw "Download produced an empty installer: $url"
        }
        Move-Item -Force $partial $InstallerPath
    } else {
        Write-Host "Using cached $InstallerPath"
    }

    $innoextract = Get-InnoextractPath
    if (-not $innoextract) {
        throw "innoextract not found. Install a current release from https://github.com/crazy-max/innoextract/releases."
    }
    $info = @(Invoke-NativeStep { & $innoextract --info $InstallerPath 2>&1 })
    $infoExitCode = $LASTEXITCODE
    if ($infoExitCode -ne 0 -or (($info -join "`n") -notmatch '(?i)setup data version')) {
        throw "innoextract $innoVersion could not inspect the official installer '$InstallerPath'. The installer uses a newer or unsupported Inno Setup format."
    }

    # Keep staging beside the cache so promotion is a same-volume directory
    # move instead of a potentially non-atomic cross-filesystem copy.
    $extractRoot = Join-Path $cacheParent ".innoextract-stage-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Force -Path $extractRoot | Out-Null
    try {
        Write-Host "Extracting with innoextract $innoVersion to the Windows client cache"
        Invoke-NativeStep { & $innoextract --silent --extract --output-dir $extractRoot $InstallerPath }
        if ($LASTEXITCODE -ne 0) {
            throw "innoextract failed (exit $LASTEXITCODE) for $InstallerPath"
        }

        $sourceRoot = Join-Path $extractRoot 'app'
        if (-not (Test-Path (Join-Path $sourceRoot 'Vintagestory.exe'))) {
            $sourceRoot = $extractRoot
        }
        foreach ($required in @('Vintagestory.exe', 'VintagestoryLib.dll', 'assets/game/shaders')) {
            if (-not (Test-Path (Join-Path $sourceRoot $required))) {
                throw "innoextract completed but the Windows client is missing '$required'."
            }
        }
        $extractedVersion = Get-WindowsClientVersion -ClientDir $sourceRoot
        if ($extractedVersion -ne $RequestedVersion) {
            $reported = if ($extractedVersion) { $extractedVersion } else { 'unknown' }
            throw "Installer extracted Vintage Story $reported, requested $RequestedVersion."
        }

        $backupDir = Join-Path $cacheParent ".package-client-backup-$([Guid]::NewGuid().ToString('N'))"
        $promoted = $false
        try {
            if (Test-Path $cacheDir) { Move-Item -Path $cacheDir -Destination $backupDir }
            Move-Item -Path $sourceRoot -Destination $cacheDir
            $promoted = $true
        } catch {
            if (-not (Test-Path $cacheDir) -and (Test-Path $backupDir)) {
                Move-Item -Path $backupDir -Destination $cacheDir
            }
            throw
        } finally {
            if ($promoted -and (Test-Path $backupDir)) {
                Remove-Item -Recurse -Force $backupDir -ErrorAction SilentlyContinue
            }
        }
    } finally {
        if (Test-Path $extractRoot) { Remove-Item -Recurse -Force $extractRoot -ErrorAction SilentlyContinue }
    }

    if (Test-Path (Join-Path $cacheDir 'Vintagestory.exe')) { return $cacheDir }
    throw "Extraction completed without producing $cacheDir/Vintagestory.exe."
}

Push-Location $repoRoot
try {
    Show-HostCaps -Only 'win-x64' | Out-Null
    $vanillaDir = if ($VanillaDir) {
        [IO.Path]::GetFullPath($VanillaDir)
    } else {
        Resolve-WindowsVanilla -RepoRoot $repoRoot -RequestedVersion $Version -InstallerPath $ClientArchive
    }
    if (-not (Test-Path (Join-Path $vanillaDir 'Vintagestory.exe'))) {
        throw "Vanilla Windows install not found: $vanillaDir"
    }
    $libOut = Join-Path $repoRoot 'build/VintagestoryLib/bin/Release/net10.0'
    $launcherOut = Join-Path $repoRoot 'Optimum.Launcher/bin/Release/net10.0'
    $patcherOut = Join-Path $repoRoot 'Optimum.Patcher/bin/Release/net10.0'

    if (-not (Test-Path (Join-Path $libOut 'VintagestoryLib.dll'))) {
        throw "Build output not found. Run: dotnet build VintageStory.slnx -c Release"
    }
    # Use the compiled engine as the donor for the launcher's runtime transplant.
    # The staged game keeps its local vanilla engine intact.
    $compiledLib = Join-Path $libOut 'VintagestoryLib.dll'

    $launcherExe = Join-Path $launcherOut 'Optimum.exe'
    if (-not (Test-Path $launcherExe)) {
        $launcherOut = Join-Path $launcherOut 'win-x64'
        $launcherExe = Join-Path $launcherOut 'Optimum.exe'
        if (-not (Test-Path $launcherExe)) {
            Write-Host 'Building the win-x64 Optimum launcher...'
            $launcherProject = Join-Path $repoRoot 'Optimum.Launcher/Optimum.Launcher.csproj'
            $dotnetBuildCmd = if ($resolvedDotnetExe) { $resolvedDotnetExe } else { 'dotnet' }
            Invoke-NativeStep { & $dotnetBuildCmd build $launcherProject -c Release -r win-x64 --self-contained false -p:UseAppHost=true --nologo --disable-build-servers }
            if ($LASTEXITCODE -ne 0) { throw 'Could not build the win-x64 Optimum launcher.' }
        }
    }
    foreach ($requiredLauncherFile in @('Optimum.exe', 'Optimum.dll', 'Optimum.deps.json', 'Optimum.runtimeconfig.json')) {
        if (-not (Test-Path (Join-Path $launcherOut $requiredLauncherFile))) {
            throw "Launcher output not found: $requiredLauncherFile"
        }
    }
    foreach ($requiredPatcherFile in @('Optimum.Patcher.dll', 'Optimum.Patcher.deps.json', 'Optimum.Patcher.runtimeconfig.json', 'Mono.Cecil.dll')) {
        if (-not (Test-Path (Join-Path $patcherOut $requiredPatcherFile))) {
            throw "Patcher output not found: $requiredPatcherFile"
        }
    }

    Write-Host 'Preparing runtime donors...'
    $runtimeDonorDir = Join-Path $repoRoot '.vanilla/win-x64/runtime-donors'
    & (Join-Path $PSScriptRoot 'prepare-runtime-donors.ps1') -VanillaDir $vanillaDir -RuntimeDonorDir $runtimeDonorDir -Configuration Release
    if ($LASTEXITCODE -ne 0) { throw 'Runtime donor preparation failed.' }
    $runtimeDonorRoot = Join-Path $repoRoot '.build/runtime-donors'
    $essentialsDonor = Get-ChildItem -Path (Join-Path $runtimeDonorRoot 'VSEssentials') -Recurse -Filter 'VSEssentials.dll' -File |
        Where-Object { $_.FullName -notmatch '[/\\]obj[/\\]' } | Select-Object -First 1 -ExpandProperty FullName
    $survivalDonor = Get-ChildItem -Path (Join-Path $runtimeDonorRoot 'VSSurvivalMod') -Recurse -Filter 'VSSurvivalMod.dll' -File |
        Where-Object { $_.FullName -notmatch '[/\\]obj[/\\]' } | Select-Object -First 1 -ExpandProperty FullName
    if (-not $essentialsDonor -or -not $survivalDonor) {
        throw 'Runtime mod donor output not found.'
    }

    # Read the Optimum release version. The -Version parameter selects the Vintage Story release.
    $optVer = (Get-Content (Join-Path $repoRoot 'VERSION') -Raw).Trim()

    if (-not $OutputDir) { $OutputDir = $repoRoot }
    $name = "Optimum-v$optVer-win-x64"
    $stageDir = Join-Path $OutputDir $name

    # Fresh copy of the vanilla install. Leaves .vanilla untouched.
    Write-Host "Copying vanilla install to $stageDir..."
    if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
    if (Test-WindowsHost -and (Get-Command robocopy.exe -ErrorAction SilentlyContinue)) {
        & robocopy.exe "$vanillaDir" "$stageDir" /E /NFL /NDL /NJH /NJS /NP /R:3 /W:1 *>&1 | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "robocopy failed (exit code $LASTEXITCODE)." }
        $global:LASTEXITCODE = 0
    } else {
        Copy-Item -Recurse -Force $vanillaDir $stageDir
    }
    Copy-Item -Force (Join-Path $repoRoot 'scripts/uninstall.ps1') (Join-Path $stageDir 'uninstall.ps1')

    # Keep the engine and built-in mods vanilla. The launcher patches copies at startup.
    Write-Host 'Installing launcher, patcher, and runtime donors...'
    $apiOut = Join-Path $repoRoot (Join-Path 'bin' (Join-Path 'Release' 'net10.0'))
    Copy-Item -Force (Join-Path $apiOut 'Optimum.Api.Contracts.dll') $stageDir
    Copy-Item -Force (Join-Path $apiOut 'Optimum.GameContent.dll') $stageDir
    Copy-Item -Force (Join-Path $apiOut 'cairo-sharp.dll') (Join-Path $stageDir 'Lib')
    Copy-Item -Force (Join-Path $apiOut 'cairo-sharp.dll') (Join-Path $stageDir 'Lib/CairoSharp.dll')

    foreach ($launcherFile in @('Optimum.exe', 'Optimum.dll', 'Optimum.deps.json', 'Optimum.runtimeconfig.json')) {
        Copy-Item -Force (Join-Path $launcherOut $launcherFile) $stageDir
    }
    # Preserve the managed launcher dependencies (OpenTK, SkiaSharp, Cecil).
    # The deps file names these assemblies, but .NET does not bundle them into
    # Optimum.dll, so a fixed list of the apphost/config files is not enough.
    # Exclude OpenTK.Audio.OpenAL.dll (loads from Lib/ alongside openal32.dll)
    # and game-owned/Lib-owned assemblies so Optimum.Launcher's build output can
    # never overwrite the pristine vanilla VintagestoryAPI.dll checked at launch.
    $excludedLauncherDlls = @(
        'OpenTK.Audio.OpenAL.dll',
        'VintagestoryAPI.dll',
        'VintagestoryLib.dll',
        'Vintagestory.dll',
        'cairo-sharp.dll',
        'CairoSharp.dll'
    )
    Get-ChildItem -Path $launcherOut -Filter '*.dll' -File |
        Where-Object { $excludedLauncherDlls -notcontains $_.Name } |
        ForEach-Object { Copy-Item -Force $_.FullName $stageDir }
    # The launcher hosts the game in its own process, and its generated runtimeconfig
    # names only Microsoft.NETCore.App. Mirror the shared frameworks vanilla's own
    # runtimeconfig names (Microsoft.WindowsDesktop.App for Eto.Wpf/PresentationFramework),
    # or ShowMessageBox throws FileNotFoundException and hides the real startup error.
    & (Join-Path $PSScriptRoot 'sync-runtimeconfig-frameworks.ps1') `
        -LauncherConfig (Join-Path $stageDir 'Optimum.runtimeconfig.json') `
        -VanillaConfig (Join-Path $stageDir 'Vintagestory.runtimeconfig.json')
    if (-not $?) { throw 'Could not sync the launcher runtimeconfig frameworks with vanilla.' }
    # Managers that launch the game executable by its vanilla name
    # (StoryForge launches Vintagestory.exe directly) must get the Optimum
    # launcher, not a vanilla start. The apphost embeds the managed entry
    # name (Optimum.dll), so a byte copy still loads and runs the launcher;
    # Optimum.runtimeconfig.json and Optimum.dll are already staged above.
    Copy-Item -Force (Join-Path $launcherOut 'Optimum.exe') (Join-Path $stageDir 'Vintagestory.exe')
    # Native assets for the launcher's patch-progress splash screen (OpenTK's
    # GLFW, SkiaSharp's text renderer). .NET's default native resolver looks
    # for these under runtimes/<rid>/native/ relative to the app base
    # directory, so the folder structure must be preserved, not flattened.
    $launcherRuntimes = Join-Path $launcherOut 'runtimes'
    if (Test-Path $launcherRuntimes) {
        Copy-Item -Recurse -Force $launcherRuntimes $stageDir
    }
    foreach ($patcherFile in @('Optimum.Patcher.dll', 'Optimum.Patcher.deps.json', 'Optimum.Patcher.runtimeconfig.json')) {
        Copy-Item -Force (Join-Path $patcherOut $patcherFile) $stageDir
    }
    Get-ChildItem -Path $patcherOut -Filter 'Mono.Cecil*.dll' -File |
        ForEach-Object { Copy-Item -Force $_.FullName $stageDir }

    $optimumDir = Join-Path $stageDir '.optimum'
    $donorDir = Join-Path $optimumDir 'donors'
    $vanillaModDir = Join-Path $optimumDir 'vanilla/Mods'
    New-Item -ItemType Directory -Force -Path $donorDir, $vanillaModDir | Out-Null
    [IO.File]::WriteAllText(
        (Join-Path $optimumDir 'standalone-install'),
        'Optimum standalone package',
        (New-Object System.Text.UTF8Encoding($false)))

    $donorFiles = @(
        @($compiledLib, 'VintagestoryLib.Donor.dll'),
        @((Join-Path $apiOut 'Optimum.Api.Contracts.dll'), 'VintagestoryAPI.Contracts.dll'),
        @((Join-Path $apiOut 'cairo-sharp.dll'), 'cairo-sharp.dll'),
        @($essentialsDonor, 'VSEssentials.Donor.dll'),
        @($survivalDonor, 'VSSurvivalMod.Donor.dll')
    )
    foreach ($donor in $donorFiles) {
        Copy-Item -Force $donor[0] (Join-Path $donorDir $donor[1])
        $sourcePdb = [IO.Path]::ChangeExtension($donor[0], '.pdb')
        if (Test-Path $sourcePdb) {
            Copy-Item -Force $sourcePdb (Join-Path $donorDir ([IO.Path]::ChangeExtension($donor[1], '.pdb')))
        }
    }
    foreach ($modName in @('VSEssentials', 'VSSurvivalMod')) {
        Copy-Item -Force (Join-Path $stageDir "Mods/$modName.dll") $vanillaModDir
        $modPdb = Join-Path $stageDir "Mods/$modName.pdb"
        if (Test-Path $modPdb) { Copy-Item -Force $modPdb $vanillaModDir }
    }

    # Apply optimized shaders.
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
    # Windows PowerShell 5.1 (what the Windows installer launches) defaults
    # those cmdlets to the system codepage when a file has no BOM, silently
    # mangling every non-ASCII character the vanilla lang files contain -
    # the degree sign turned "°C" into "Â°C" in the shipped
    # 0.2.2 build. File.ReadAllText/WriteAllText with an explicit encoding
    # is not PowerShell-version-dependent.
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
            $insertion = ($lines -join "`r`n")
            $dstText = $dstText.TrimEnd()
            if ($dstText.EndsWith('}')) {
                $dstText = $dstText.Substring(0, $dstText.Length - 1).TrimEnd()
                if (-not $dstText.EndsWith(',')) { $dstText += ',' }
                $dstText += "`r`n" + $insertion + "`r`n}"
            }
            [System.IO.File]::WriteAllText($dstFile, $dstText, $utf8NoBom)
        }
    }

    # Validate the staged assets before shipping them. A partial innoextract
    # extraction or a poisoned .vanilla cache carries zero-byte or
    # truncated files into the stage, and a truncated shader then kills the
    # game at startup with an opaque GL error (the 0.2.1 "blur.vsh ...
    # unexpected $end at <EOF>" reports). Fail the package with a clear
    # message instead.
    $stageAssets = Join-Path $stageDir 'assets'
    $zeroByte = @(Get-ChildItem -Path $stageAssets -Recurse -File |
        Where-Object { $_.Length -eq 0 -and $_.Name -notlike 'version-*.txt' })
    if ($zeroByte.Count -gt 0) {
        $names = ($zeroByte | Select-Object -First 10 | ForEach-Object { $_.FullName }) -join "`n  "
        throw "Staged assets contain $($zeroByte.Count) zero-byte file(s); the vanilla extraction is corrupt. Delete '$vanillaDir' and re-run to re-extract.`n  $names"
    }
    $badShaders = @(Get-ChildItem -Path (Join-Path $stageAssets 'game/shaders') -File |
        Where-Object { $_.Extension -in '.vsh', '.fsh', '.gsh' } |
        Where-Object { (Get-Content $_.FullName -Raw) -notmatch 'void\s+main' })
    if ($badShaders.Count -gt 0) {
        $names = ($badShaders | ForEach-Object { $_.Name }) -join ', '
        throw "Staged shader(s) truncated or corrupt (no 'void main'): $names. Delete '$vanillaDir' and re-run to re-extract."
    }

    # Remove installer artifacts.
    Get-ChildItem -Path $stageDir -Filter 'unins000.*' | Remove-Item -Force

    foreach ($requiredStageFile in @(
        'Optimum.exe',
        'Optimum.dll',
        'Optimum.Patcher.dll',
        'uninstall.ps1',
        'Vintagestory.exe',
        '.optimum/donors/VintagestoryLib.Donor.dll',
        '.optimum/donors/VintagestoryAPI.Contracts.dll',
        '.optimum/donors/cairo-sharp.dll',
        '.optimum/donors/VSEssentials.Donor.dll',
        '.optimum/donors/VSSurvivalMod.Donor.dll',
        '.optimum/vanilla/Mods/VSEssentials.dll',
        '.optimum/vanilla/Mods/VSSurvivalMod.dll',
        '.optimum/standalone-install'
    )) {
        if (-not (Test-Path (Join-Path $stageDir $requiredStageFile))) {
            throw "Required package file not found: $requiredStageFile"
        }
    }

    Test-StagedVanillaIntegrity -StageDir $stageDir -RepoRoot $repoRoot -GameVersion $Version

    $completionMarker = Join-Path $stageDir '.optimum/package-complete'
    [IO.File]::WriteAllText(
        $completionMarker,
        "Package validation completed for Optimum $optVer",
        (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "Folder ready: $stageDir" -ForegroundColor Green

    if ($Zip) {
        $zipPath = Join-Path $OutputDir "$name.zip"
        if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
        Write-Host "Packaging $name.zip..."
        Compress-Archive -Path (Join-Path $stageDir '*') -DestinationPath $zipPath -CompressionLevel Optimal
        $size = [math]::Round((Get-Item $zipPath).Length / 1MB)
        Write-Host "Done: $zipPath (${size}MB)" -ForegroundColor Green
    }
} finally {
    Pop-Location
}
