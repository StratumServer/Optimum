<div align="center">
  <img src="logo.svg" width="128" height="128" alt="Optimum"/>
  <h1>Optimum</h1>
</div>

[![License](https://img.shields.io/badge/license-composite-blue)](LICENSE)
[![VS Version](https://img.shields.io/badge/Vintage%20Story-1.22.7-green)](https://www.vintagestory.at)
[![Stars](https://img.shields.io/github/stars/StratumServer/Optimum?logo=github&style=flat)](https://github.com/StratumServer/Optimum/stargazers)

Optimum is a high-performance, client-side fork of [Vintage Story](https://www.vintagestory.at).

Read the [Optimum Privacy Policy](PRIVACY.md) for the information handled by the build scripts, installers, launcher, and patcher.

## Features

- Background FPS limiter (30 FPS when alt-tabbed)
- Precise frame pacing (hybrid sleep/yield/spin, fixes stutter)
- Entity shadow distance culling (skip draws beyond 80 blocks)
- Shadow far vegetation skip (skip foliage in far cascade)
- Entity render distance pre-cull (skip render before matrix work)
- Dynamic light radius scaling (35-60 blocks based on view distance)
- Chiseled block LOD (solid cube beyond threshold, 83x vertex reduction)
- Entity repulsion distance gate (skip physics beyond 64 blocks)
- Weather wind throttle (cache lookups for 4 frames)
- Particle distance gate (skip emitters beyond 48 blocks)
- FSR 1.0 upscaling (EASU + RCAS; Quality/Balanced/Performance render scale)
- Smart chunk culling (scale the occlusion-culling threshold with view distance)
- Map page cache (8x8-chunk GPU texture array, single draw call, BC7, disk-persisted)
- Dynamic light scan reuse (reuse the previous frame's scan while standing still)
- Entity light batching (group visible entity light samples per chunk)
- Entity shader state cache (share view/water uniforms and animation UBO per pass)
- Ambient sound position throttling (skip updates when stationary)
- Fly sound volume deduplication (skip updates below 1% change)
- Name-tag frustum reuse (IsRendered flag instead of recomputing)
- Animation check reorder (distance before frustum)
- Lock contention reduction (10 locks to System.Threading.Lock)
- BlockPos reuse in particle ticks (99.9% GC reduction in that path)
- Mouse wheel fix at low sensitivity (#9710)
- Creative search cache crash containment (a mod exception no longer kills the client)
- BFS chunk visibility culling (breadth-first flood over the per-chunk face-connectivity graph, ~5x faster visibility walk)
- GPU indirect draw (glMultiDrawElementsIndirect batching, ~0.05 ms/frame CPU submission)
- SIMD frustum culling (AVX2/NEON acceleration, ~68% elimination rate)
- MeshPart pool (recycles CustomMeshDataPart buffers per chunk, ~88% less per-chunk allocation)
- Item render info reuse (ThreadStatic scratch on the GUI render path, 104 B/slot to 0)
- Ecosystem mod compatibility guard (detects komet, optitime, tungsten, synergy; yields conflicting features automatically)

Some optimizations in this repository do not yet reach the shipped game. The per-patch shipping status is tracked in the release notes for each version.

## Getting Started

Optimum compiles from source because Vintage Story is proprietary. The installer checks the official client download size and available workspace space before building. It validates the cached archive and keeps a partial download so a retry can resume when the server supports byte ranges. Subsequent builds reuse the cache.

### Graphical installer

`Optimum.Installer` is a cross-platform Avalonia wizard: it checks and acquires the prerequisites, downloads and decompiles the client, builds the patched runtime, and installs it, all with a progress log and a rollback on failure. A published installer does not need an existing checkout. It clones the matching Optimum source into the user's cache before the build.

The `release-installer.yml` workflow packs the Windows and Linux builds with Velopack, so an installed copy updates itself. Release assets follow the `Optimum-v<version>-<rid>-Installer.<ext>` pattern (`Optimum-v0.4.10-win-x64-Setup.exe` plus a portable zip, `Optimum-v0.4.10-linux-x64-Installer.AppImage`). The macOS builds are archival only. Nothing is code-signed yet, so Windows SmartScreen and macOS Gatekeeper warn on first run; on macOS the installer runs from a source build.

When a GitHub release is published, `release-overlay.yml` builds native Linux and Windows overlays and attaches each archive with its matching `optimum-manifest-<rid>.json`. RiftLauncher uses the manifest for that platform to verify the archive and every staged file before patching a game installation.

#### Verifying download integrity and VirusTotal reports

Every release publishes a `## Checksums and scans` table containing SHA-256 digests for all installer assets and Velopack feed metadata. To verify the hash of a downloaded binary locally:

- **Windows (Command Prompt / PowerShell):** `certutil -hashfile <file> SHA256` or `Get-FileHash <file> -Algorithm SHA256`
- **Linux:** `sha256sum <file>`
- **macOS:** `shasum -a 256 <file>`

VirusTotal report links in the table reflect automated scans from third-party antimalware engines. These reports are advisory: they indicate engine findings at scan time, not an absolute guarantee of safety or a substitute for platform code signing. Velopack feeds (`assets.*.json`, `*.nupkg`) and update metadata are listed by hash only and not submitted for binary scan analysis.

```bash
git clone https://github.com/StratumServer/Optimum.git
cd Optimum
make installer-test                 # build and test the installer (no bootstrap)
dotnet run --project Optimum.Installer -c Release
```

### Command line

`Optimum.Cli` is the same engine without a window, for scripting and CI:

```bash
optimum preflight --json                                   # prerequisite report
optimum build --acknowledge-decompile --output /abs/out    # decompile, patch, build, package
optimum build --acknowledge-decompile --acquire-source --output /abs/out # also clone source when outside a checkout
optimum install --package /abs/out/Optimum-v* --install-dir ~/.local/share/optimum
optimum uninstall --install-dir ~/.local/share/optimum
```

`build` decompiles your copy of Vintage Story locally and requires `--acknowledge-decompile`. `--acquire-source` performs a shallow HTTPS clone at the matching release tag and caches it under the platform's user cache directory. Pass `--source-cache <absolute-path>` to override the cache root.

The sections below are the original per-platform scripts. They still work:

- [Linux](#linux)
- [Windows](#windows)
- [macOS](#macos)

### Linux

**Interactive installer** (guided, checks and installs prerequisites):

```bash
git clone https://github.com/StratumServer/Optimum.git
cd Optimum
./scripts/install-linux.sh
```

The installer shows a ✓/✗ checklist of required tools, offers to install anything missing, asks where to install (default: `~/.local/share/optimum`), and creates a menu entry. Run the game from the menu or with `~/.local/share/optimum/optimum-launch.sh`.

**ModDB 1-click mod installation (`vintagestorymodinstall://`):**

On Linux, Optimum's `.desktop` entry registers `MimeType=x-scheme-handler/vintagestorymodinstall;` and passes `%u` to `optimum-launch.sh`, which validates the URI and forwards `-i <uri>` to the client. Existing default-handler associations are preserved unless you opt in explicitly (via the installer Options screen, `optimum install --shortcuts menu,uri`, or `./scripts/install-linux.sh --set-default-uri-handler`).

Vintage Story and Optimum share the user-session named pipe `SingleInstanceVintageStoryWithUriScheme` for URI forwarding:
- When a client instance is already running (whether Optimum, vanilla Vintage Story, or one of multiple Optimum installs), the first instance that started owns the pipe listener and receives the `-i` install request inside its own window and active data path (returning to the main menu first if a world is loaded).
- When no client is running, the default XDG handler launches that installation with its configured `--dataPath` and opens the ModDB download prompt on startup.

**AppImage** (single portable executable, no install):

```bash
git clone https://github.com/StratumServer/Optimum.git
cd Optimum
make package-appimage
chmod +x Optimum-v0.4.10-linux-x64.AppImage
./Optimum-v0.4.10-linux-x64.AppImage
```

If `appimagetool` is missing, the script downloads it (14MB, once) into `.tools/`.

**Manual build** (for development or full control):

```bash
git clone https://github.com/StratumServer/Optimum.git
cd Optimum
make check    # report which tools are installed (installs nothing)
make build    # bootstrap + build
make run      # build, deploy, and launch client
```

Requires .NET 10 SDK, bash, python3, git, curl, perl.

**NixOS** (non-FHS distribution):

The source installer uses the repository's locked Nix development shell for the
.NET SDK and bootstrap commands. From the Prerequisites screen, copy its command
and run it in a terminal. If flakes are already enabled in your Nix settings,
the shorter `nix develop` command works from the repository root. Otherwise the
installer's command enables flakes only for that invocation. Restart the
installer from the resulting shell so it inherits the SDK and tools. This does
not change a Nix profile or system configuration.

For a manual source build, enable flakes for that command and enter the shell:

```sh
nix --extra-experimental-features 'nix-command flakes' develop --no-update-lock-file
```

The committed `flake.lock` pins nixpkgs. The shell supplies the .NET SDK 10
compatible with `global.json`, Git, Perl, Python 3, curl, tar, coreutils, and
PowerShell. Run `scripts/tests/nixos-dev-shell-smoke.sh` inside the shell to
record the OS release, selected SDK, and prerequisite check. If Nix cannot
provide a package for your architecture, use Nix package search for that tool
and add an available package to a user development shell.

The packaged launcher and game are glibc binaries as well, so run the AppImage
through `appimage-run` with the runtime dependencies exposed. In the NixOS
configuration:

```nix
programs.appimage.enable = true;
programs.appimage.binfmt = true;
programs.appimage.package = pkgs.appimage-run.override {
  extraPkgs = pkgs: [
    pkgs.dotnet-runtime
    pkgs.openal
    pkgs.gtk3
  ];
};
```

Then run the `.AppImage` normally. `dotnet-runtime` exposes the .NET runtime
for the launcher, and `openal` and `gtk3` cover the game's audio and UI native
libraries. Add or remove entries if your build needs a different native set.

### Windows

**Interactive installer** (PowerShell panel; checks prerequisites, offers downloads, choose install folder):

```powershell
git clone https://github.com/StratumServer/Optimum.git
cd Optimum
.\install-windows.cmd
```

The installer detects .NET 10 SDK, Git and ilspycmd. Missing tools show with a "Download" checkbox that opens the install page. Choose the install directory, click Install. Done. The Vintage Story client is always downloaded from vintagestory.at and checked against the checksums pinned in `forks.json` (`vintageStoryPins`) before it is extracted and patched. A copy of Vintage Story installed on your machine is never used as a source.

**Manual build** (PowerShell):

```powershell
.\scripts\bootstrap.ps1                        # download, decompile, clone forks, patch
dotnet build VintageStory.slnx -c Release      # compile optimized DLLs
.\scripts\package.ps1                          # build Optimum-v0.4.10-win-x64/ folder
.\scripts\package.ps1 -Zip                     # folder + portable zip
```

Requires .NET 10 SDK, Git for Windows, and PowerShell 5.1+.

### macOS

```bash
git clone https://github.com/StratumServer/Optimum.git
cd Optimum
make build
./scripts/package-macos.sh --arch arm64        # Apple Silicon .dmg
./scripts/package-macos.sh --arch x64          # Intel .dmg
```

Open the .dmg and drag Optimum.app to Applications. Requires .NET 10 SDK, bash, python3, git, curl, perl.

## Updating in place

When a newer release exists, the main menu shows `Update to v<version>` under the Optimum line. The button appears
only for a game folder patched in place (by RiftLauncher or `optimum patch`); an install made by the Optimum installer
keeps the link to the release page.

1. The game reads the manifest and overlay SHA-256 digests from the GitHub Releases API over HTTPS, then downloads the
   assets and stages them under `.optimum/pending/<version>-<rid>/`. Nothing the game has loaded is touched.
2. The manifest bytes must match the digest reported for that asset by GitHub. Its archive size and digest must match
   GitHub's metadata too; the archive and every extracted file are then checked against the manifest, and the archive
   may carry no file the manifest does not list. A missing or malformed API digest disables one-click updating.
3. "Restart to finish updating" closes the game and runs the staged `optimum.exe apply-update`, which waits for the
   game to exit, takes a copy of every file the patch can write (`.optimum/rollback/`), patches, checks what it wrote
   and starts the game again. If any step fails it puts the copy back, so the previous version stays installed, and the
   next start says so.

The updater relies on GitHub's HTTPS API response as the trusted source for release asset digests. This protects against
asset corruption or a download that differs from the published asset, but it does not independently authenticate the
release publisher: anyone able to change the release and its API metadata can replace both. The update stays off, and
the menu keeps the plain link, when usable API digests are unavailable, when the game folder is not patched in place,
or when `OPTIMUM_MANAGED_BY` is set. A launcher that updates installs itself should set that variable when it starts
the game, so two updaters never work on one folder.

## Settings

Optimum persists its runtime settings to `ModConfig/optimum.json` inside your
Vintage Story data path. The file is created with defaults on first run.
The `.optimum/` directory under the same data path holds launcher state
(donor assemblies, the patched-assembly cache, and the shader compatibility
report), not user settings.

The data path depends on the platform:

| Platform | Data path |
|---|---|
| Windows | `%APPDATA%\VintagestoryData` |
| Linux | `~/.config/VintagestoryData` |
| macOS | `~/Library/Application Support/VintagestoryData` |

Older macOS installs may still have `~/.config/VintagestoryData`; the game
moves that folder to the new location on first run.

The client reads the file once at startup, so a full restart is required
after editing it. When troubleshooting world-generation problems, the four
relevant keys are `ChunkReadPoolEnabled`, `ChunkReadPoolWorkers`,
`ChunkDeserializeParallel`, and `ChunkDeserializeParallelMinY`.

## Build

### Targeting a Vintage Story version

`forks.json`'s `vintageStoryVersion` picks the default; override per build
with `VERSION`:

```bash
make bootstrap VERSION=1.22.7     # official source throughout (default)
make bootstrap VERSION=1.22.6     # decompiles 1.22.6 engine, forks from 1.22.7 source (compatible)
make bootstrap VERSION=1.22.5     # decompiles 1.22.5 engine, forks from 1.22.7 source (compatible)
dotnet build VintageStory.slnx -c Release
```

When Anego ships a new client version, see
[`docs/vintage-story-version-updates.md`](docs/vintage-story-version-updates.md)
for the two ways to target it - bumping `forks.json` to real upstream source
(preferred, always try this first) versus a temporary bridge-patch
reconstruction from the compiled client (stopgap, only when upstream source
isn't public yet).

### Packaging for distribution

The managed patches use platform-agnostic IL. Each package obtains the official
client for the target platform. The Windows package keeps the official files
intact and ships the Optimum launcher, Cecil patcher, runtime donors and
optimized shaders; the launcher patches selected assembly copies at startup.
The Linux and macOS packages apply the same Cecil, API and runtime donor
patches while packaging. A patch reaches players only when a Cecil target, an
API rule or a runtime donor manifest owns it.

The complete 0.3.0 shipping inventory appears in
[`docs/patch-shipping-audit-0.3.0.md`](docs/patch-shipping-audit-0.3.0.md).

```bash
make package              # all targets this host can produce
make package-linux        # tar.gz
make package-appimage     # single .AppImage executable
make package-macos        # .dmg (ARCH=arm64 or x64)
make package-win          # Windows zip (native Windows or off-platform with innoextract >= 1.11)
```

Or call the scripts directly:

```bash
./scripts/package-linux.sh                     # Optimum-v0.4.10-linux-x64.tar.gz
./scripts/package-linux.sh --format zip
./scripts/package-linux.sh --format appimage   # Optimum-v0.4.10-linux-x64.AppImage
./scripts/package-macos.sh --arch arm64        # Apple Silicon .dmg
./scripts/package-macos.sh --arch x64          # Intel .dmg
./scripts/package-all.sh                       # all capable targets at once
./scripts/package-all.sh --targets linux-x64,osx-arm64
```

The Linux script renames the launcher to Optimum, repoints run.sh, swaps the window icon, and brands the .desktop entry. The macOS script assembles Optimum.app (renamed launcher, Icon.icns from the logo, rebranded Info.plist) and builds a drag-to-Applications .dmg. Off-Windows Windows packaging downloads the official `vs_install_win-x64_<version>.exe` into `.vanilla/archives/` and extracts it with `innoextract` 1.11 or newer when no matching `.vanilla/win-x64/package-client` cache exists. A matching package cache is reused without the extractor, and a fresh extraction leaves the bootstrap/decompile cache at `.vanilla/win-x64/vintagestory` intact for `make run` and `make patch-il`. Pass `-ClientArchive` to supply the installer when no matching package cache exists.

### Host prerequisites for packaging

Beyond the build requirements (.NET 10 SDK, bash, git, curl, perl), packaging needs:

| Tool | What it does | Install |
|---|---|---|
| `appimagetool` | Builds .AppImage (downloaded to .tools/ on first use) | auto or `sudo apt install appimagetool` |
| `pwsh` | Windows packaging off-platform (win-x64 target only) | [Install PowerShell](https://learn.microsoft.com/en-us/powershell/scripting/install/installing-powershell) |
| `innoextract` >= 1.11 | Extracts the official Inno Setup 6.4.3 Windows client when no matching package cache exists | [Current releases](https://github.com/crazy-max/innoextract/releases) (distro 1.9 is too old) |
| Windows interoperability (`wslpath` + Windows PowerShell) | Runs the official Inno 6.4.3 installer into a disposable directory when bootstrapping win-x64 from WSL | included with WSL |
| `mkisofs` / `genisoimage` | Creates hybrid HFS image for .dmg on Linux | `sudo apt install cdrtools` or `genisoimage` |
| `cmake` + `git` | Build libdmg-hfsplus (compiled once into .tools/) | `sudo apt install cmake git` |

Linux and macOS packaging runs with bash. No PowerShell required for those targets.

### Host x target matrix

| Produce ↓ \ on → | Linux host | macOS host | Windows host |
|---|---|---|---|
| **linux-x64** | ✅ tar.gz / AppImage | ✅ tar.gz | ✅ tar.gz |
| **osx-x64 / osx-arm64** | ✅ unsigned .dmg | ✅ signed .dmg (hdiutil) | ⚠️ .tar.gz fallback |
| **win-x64** | ✅ pwsh + innoextract >= 1.11, or package-client cache | ✅ pwsh + innoextract >= 1.11, or package-client cache | ✅ native |

The .dmg files built on Linux are unsigned. macOS Gatekeeper shows a warning on first open; users right-click > Open to accept. For a notarizable .dmg, build on macOS with an Apple Developer certificate.

**ARM note.** Vintage Story ships native ARM clients only for macOS (`osx-arm64`). Linux and Windows have no native ARM client. Those packages are x64-only; ARM hardware runs them via emulation ([box64](https://github.com/ptitSeb/box64) on Linux, Windows-on-ARM x64 emulation).

## How It Works

Optimum decompiles the official Vintage Story client locally and compiles those sources only as patch donors. It then transplants the tracked changes into the exact official assemblies and writes matching PDBs from the same official DLL/PDB pairs. Your vanilla client or official archive provides the proprietary runtime and assets; no game binaries or symbols are stored in this repository or produced by GitHub CI.

No Harmony overhead. The launcher caches the patched assembly copies for later
launches. The game runs native compiled IL.

## Acknowledgments

Optimum drew on published techniques from these projects. No source code from any of them appears in this repository; all patches are original implementations against the decompiled vanilla baseline.

- [Stratum](https://github.com/StratumServer/Stratum) (MIT) by imtsubaki(tsu), tehtelev, & contributors - multithreaded worldgen architecture, Anego version manifest for downloads, decompile-patch-recompile build model.

## License

Optimum is a composite work. Original Optimum tools and project files in [LICENSE-SCOPE.md](LICENSE-SCOPE.md) use the [MIT License](LICENSE-MIT). Patch files, source overlays, and other paths outside that scope retain the historical terms and applicable upstream notices.

Vintage Story and the Anego-derived material remain subject to their upstream terms. See [LICENSE](LICENSE), [NOTICE](NOTICE), and the preserved historical license in [LICENSE-OPTIMUM-LEGACY-GPL-COMMONS](LICENSE-OPTIMUM-LEGACY-GPL-COMMONS).
