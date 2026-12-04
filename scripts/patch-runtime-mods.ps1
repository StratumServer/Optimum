<#
.SYNOPSIS
Stages the official Vintage Story mods with Optimum's runtime patches applied.
PowerShell mirror of patch-runtime-mods.sh.

.DESCRIPTION
Writes VSEssentials.dll and VSSurvivalMod.dll (with .pdb) patched by the runtime
donors, plus the unchanged official VSCreativeMod.dll, into ModsDir. With DonorDir,
also stages VSEssentials.Donor.dll and VSSurvivalMod.Donor.dll there.

The baseline is always the protected snapshot in .vanilla/win-x64/runtime-donors/Mods,
the same assemblies the runtime donors are decompiled from. VerifyOfficial requires
the mods already in ModsDir to be byte-identical to that snapshot, so a package never
ships patched mods built for a different client than the one it stages.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ModsDir,
    [string]$DonorDir,
    [switch]$VerifyOfficial,
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. "$PSScriptRoot/_exec.ps1"

$snapshotDir = Join-Path $repoRoot '.vanilla/win-x64/runtime-donors'
$donorRoot = Join-Path $repoRoot '.build/runtime-donors'
$mods = @(@('VSEssentials', 'vsessentials'), @('VSSurvivalMod', 'vssurvivalmod'))

if (-not (Test-Path $ModsDir)) { throw "Mods directory not found: $ModsDir" }
$snapshotManifest = Join-Path $snapshotDir 'runtime-donor-manifest.sha256'
if (-not (Test-Path $snapshotManifest)) {
    throw "Runtime donor snapshot not found in $snapshotDir. Run scripts/bootstrap.ps1 first."
}

# Check the client before the donor build, so a mismatch fails fast.
if ($VerifyOfficial) {
    $manifest = Get-Content -LiteralPath $snapshotManifest
    foreach ($name in @('VSEssentials', 'VSSurvivalMod', 'VSCreativeMod')) {
        $expected = $null
        foreach ($line in $manifest) {
            if ($line -match "^([0-9a-fA-F]{64})\s+\./Mods/$name\.dll$") { $expected = $Matches[1]; break }
        }
        $actual = Join-Path $ModsDir "$name.dll"
        if (-not $expected -or -not (Test-Path $actual) -or
            (Get-FileHash -Algorithm SHA256 -LiteralPath $actual).Hash -ne $expected) {
            throw "$actual does not match the official mod the runtime donors are built from ($snapshotDir). If the client cache was modified, delete it and re-run packaging. If the client is a different Vintage Story build, bootstrap that version first."
        }
    }
}

# The donors must always come from the protected snapshot, whatever vanilla client is being packaged.
& (Join-Path $PSScriptRoot 'prepare-runtime-donors.ps1') `
    -VanillaDir (Join-Path $repoRoot '.vanilla/win-x64/vintagestory') `
    -RuntimeDonorDir $snapshotDir `
    -Configuration $Configuration
if ($LASTEXITCODE -ne 0) { throw 'Runtime donor preparation failed.' }

$workDir = Join-Path ([IO.Path]::GetTempPath()) ('optimum-runtime-mods-' + [Guid]::NewGuid().ToString('N'))
try {
    foreach ($mod in $mods) {
        $name = $mod[0]
        $donor = Join-Path $donorRoot "$name/bin/$Configuration/net10.0/$name.dll"
        if (-not (Test-Path $donor)) { throw "Runtime donor not found: $donor" }
        # Each mod gets its own output directory so Cecil never resolves a sibling DLL.
        $out = Join-Path $workDir $name
        New-Item -ItemType Directory -Force -Path $out | Out-Null
        Invoke-NativeStep {
            dotnet run --project (Join-Path $repoRoot 'Optimum.Patcher') -c Release -- `
                --mod $mod[1] (Join-Path $snapshotDir "Mods/$name.dll") $donor (Join-Path $out "$name.dll")
        }
        if ($LASTEXITCODE -ne 0) { throw "Optimum.Patcher --mod $($mod[1]) failed (exit code $LASTEXITCODE)." }
    }

    foreach ($mod in $mods) {
        $name = $mod[0]
        $out = Join-Path $workDir $name
        # Never leave an older .pdb next to a newly patched DLL.
        Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $ModsDir "$name.pdb")
        Copy-Item -Force (Join-Path $out "$name.dll") $ModsDir
        if (Test-Path (Join-Path $out "$name.pdb")) { Copy-Item -Force (Join-Path $out "$name.pdb") $ModsDir }
        if ($DonorDir) {
            New-Item -ItemType Directory -Force -Path $DonorDir | Out-Null
            $donor = Join-Path $donorRoot "$name/bin/$Configuration/net10.0/$name"
            Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $DonorDir "$name.Donor.pdb")
            Copy-Item -Force "$donor.dll" (Join-Path $DonorDir "$name.Donor.dll")
            if (Test-Path "$donor.pdb") { Copy-Item -Force "$donor.pdb" (Join-Path $DonorDir "$name.Donor.pdb") }
        }
    }
    Copy-Item -Force (Join-Path $snapshotDir 'Mods/VSCreativeMod.dll') $ModsDir
} finally {
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $workDir
}
