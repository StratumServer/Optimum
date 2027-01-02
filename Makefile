# Optimum development targets.
# Requires (dev):       .NET 10 SDK, bash, python3, git, curl, perl.
# Requires (packaging): tar, curl. Optional per target:
#                         macOS .dmg on Linux -> cmake + mkisofs/genisoimage
#                         Windows package off-Windows -> pwsh + innoextract >= 1.11
# Run `make check` to see exactly what your host is missing.
# Windows: use Git Bash, WSL, or adapt to PowerShell.
#
# Packaging note: the optimized DLLs are platform-agnostic IL, so any host can
# target any platform (quality varies - see README "Host x target matrix").
# Vintage Story ships native ARM only for macOS, so Linux/Windows packages are
# x64-only; ARM there runs x64 via emulation (box64 / Windows-on-ARM).

# --- Configuration (override via env or make VAR=value) ---
CONFIGURATION ?= Release
VERSION ?= $(shell python3 -c "import json;print(json.load(open('forks.json'))['vintageStoryVersion'])" 2>/dev/null || echo 1.23.0-rc.1)
CLIENT_ARCHIVE ?=

# Paths (all overridable)
VANILLA_DIR ?= .vanilla/win-x64/vintagestory
INSTALL_DIR ?= $(HOME)/.local/share/optimum
DATA_PATH ?= $(HOME)/.config/OptimumVintagestoryData
LOG_PATH ?=
EXTRA_MOD_PATH ?= $(CURDIR)/mods
EXTRA_ORIGIN ?=

# Launch options
CONNECT ?=
OPEN_WORLD ?=
PLAY_STYLE ?= creativebuilding

# Build output locations
BUILD_OUT = build/Vintagestory/bin/$(CONFIGURATION)/net10.0
MOD_OUT = bin/$(CONFIGURATION)/net10.0

BOOTSTRAP_ARGS := --version $(VERSION)
ifneq ($(CLIENT_ARCHIVE),)
  BOOTSTRAP_ARGS += --client-archive $(CLIENT_ARCHIVE)
endif

.PHONY: help check check-patches check-patch-syntax check-compat check-shaders test-runtimeconfig bootstrap bootstrap-git-test build clean refresh patches patch-il runtime-mods deploy run run-creative run-connect \
        package package-overlay package-linux package-appimage package-macos package-win bench-scaling bench-flight bench-flight-test worldgen-benchmark-test worldgen-benchmark-smoke worldgen-benchmark \
        coverage mutate-launcher server-smoke

help: ## Show available targets
	@grep -E '^[a-z-]+:.*##' $(MAKEFILE_LIST) | sort | awk -F ':.*## ' '{printf "  %-14s %s\n", $$1, $$2}'

check: ## Report which bootstrap/packaging tools are installed (installs nothing)
	bash scripts/check-prereqs.sh

check-patches: ## Verify patch files against the current working tree
	bash scripts/check-patches.sh

check-patch-syntax: ## Verify patch syntax and headers against git apply
	bash scripts/validate-patch-syntax.sh patches
	@for bridge in patches-*-bridge; do \
		if [ -d "$$bridge" ]; then \
			bash scripts/validate-patch-syntax.sh "$$bridge" || exit 1; \
		fi; \
	done

check-compat: ## Verify patches keep vanilla multiplayer compatibility guards
	bash scripts/check-vanilla-compat.sh

check-shaders: ## Verify optimized shader overlays are not truncated
	bash scripts/validate-shader-assets.sh sources/shaders

test-runtimeconfig: ## Test runtimeconfig sync without bootstrapping the game
	pwsh -NoProfile -NonInteractive -File scripts/tests/sync-runtimeconfig-frameworks.ps1

bootstrap: ## Download client, decompile, clone forks, apply patches
	bash scripts/bootstrap.sh $(BOOTSTRAP_ARGS)

bootstrap-git-test: ## Verify cloned repositories survive Git environment overrides
	bash scripts/tests/bootstrap-git-repository.sh

build: ## Build Release (runs bootstrap if missing or incomplete)
	@if [ ! -f .bootstrap-complete ]; then $(MAKE) bootstrap; fi
	unset Platform; dotnet build VintageStory.slnx -c $(CONFIGURATION)

clean: ## Remove intermediate build files
	find . -type d -name obj -not -path './.build/*' -not -path './.vanilla/*' | xargs rm -rf
	find . -type d -name bin -not -path './.build/*' -not -path './.vanilla/*' | xargs rm -rf

refresh: ## Force full re-bootstrap from scratch
	bash scripts/bootstrap.sh --refresh $(BOOTSTRAP_ARGS)

patches: ## Extract patches from working tree
	bash scripts/extract-patches.sh

patch-il: build ## Run Cecil patcher: vanilla DLL + compiled donor → patched output
	@echo "Running IL patcher..."
	@dotnet run --project Optimum.Patcher -c $(CONFIGURATION) -- \
		$(VANILLA_DIR)/VintagestoryLib.vanilla.dll \
		build/VintagestoryLib/bin/$(CONFIGURATION)/net10.0/VintagestoryLib.dll \
		build/VintagestoryLib/bin/$(CONFIGURATION)/net10.0/VintagestoryLib-patched.dll
	@echo "Running API patcher..."
	@dotnet run --project Optimum.Patcher -c $(CONFIGURATION) -- --api \
		.vanilla/win-x64/runtime-donors/VintagestoryAPI.dll \
		$(MOD_OUT)/Optimum.Api.Contracts.dll \
		$(MOD_OUT)/VintagestoryAPI-patched.dll
	@echo ""

runtime-mods: patch-il ## Patch the official VSEssentials and VSSurvivalMod with the runtime donors into .build/runtime-mods
	@echo "Patching official mods with runtime donors..."
	@rm -rf .build/runtime-mods && mkdir -p .build/runtime-mods
	@bash scripts/patch-runtime-mods.sh .build/runtime-mods

deploy: patch-il check-shaders runtime-mods ## Deploy Cecil-patched DLLs into vanilla client dir and install dir
	@echo "Deploying to $(VANILLA_DIR)..."
	@cp build/VintagestoryLib/bin/$(CONFIGURATION)/net10.0/VintagestoryLib-patched.dll $(VANILLA_DIR)/VintagestoryLib.dll
	@cp $(BUILD_OUT)/Vintagestory.dll $(VANILLA_DIR)/
	@cp $(BUILD_OUT)/Vintagestory.runtimeconfig.json $(VANILLA_DIR)/
	@cp $(MOD_OUT)/VintagestoryAPI-patched.dll $(VANILLA_DIR)/VintagestoryAPI.dll
	@cp $(MOD_OUT)/Optimum.Api.Contracts.dll $(VANILLA_DIR)/
	@cp $(MOD_OUT)/Optimum.GameContent.dll $(VANILLA_DIR)/
	@cp .build/runtime-mods/VS* $(VANILLA_DIR)/Mods/
	@cp $(MOD_OUT)/cairo-sharp.dll $(VANILLA_DIR)/Lib/
	@cp sources/shaders/*.fsh sources/shaders/*.vsh $(VANILLA_DIR)/assets/game/shaders/
	@if [ -d "sources/mods/optimum" ]; then rm -rf "$(VANILLA_DIR)/Mods/optimum" && mkdir -p "$(VANILLA_DIR)/Mods/optimum" && cp -a sources/mods/optimum/. "$(VANILLA_DIR)/Mods/optimum/"; fi
	@if [ -d "sources/lang" ]; then for f in sources/lang/*.json; do [ -f "$$f" ] || continue; dst="$(VANILLA_DIR)/assets/game/lang/$$(basename $$f)"; [ -f "$$dst" ] || continue; python3 -c "import json,sys; s=json.load(open(sys.argv[1],encoding='utf-8-sig')); d=json.load(open(sys.argv[2],encoding='utf-8-sig')); d.update(s); json.dump(d,open(sys.argv[2],'w',encoding='utf-8'),ensure_ascii=False,indent='\t')" "$$f" "$$dst"; done; fi
	@if [ -d "$(INSTALL_DIR)" ]; then \
		echo "Deploying to $(INSTALL_DIR)..."; \
		cp build/VintagestoryLib/bin/$(CONFIGURATION)/net10.0/VintagestoryLib-patched.dll $(INSTALL_DIR)/VintagestoryLib.dll; \
		cp $(BUILD_OUT)/Vintagestory.dll $(INSTALL_DIR)/; \
		cp $(BUILD_OUT)/Vintagestory.runtimeconfig.json $(INSTALL_DIR)/; \
		cp $(MOD_OUT)/VintagestoryAPI-patched.dll $(INSTALL_DIR)/VintagestoryAPI.dll; \
		cp $(MOD_OUT)/Optimum.Api.Contracts.dll $(INSTALL_DIR)/; \
		cp $(MOD_OUT)/Optimum.GameContent.dll $(INSTALL_DIR)/; \
		cp .build/runtime-mods/VS* $(INSTALL_DIR)/Mods/; \
		cp $(MOD_OUT)/cairo-sharp.dll $(INSTALL_DIR)/Lib/; \
		cp sources/shaders/*.fsh sources/shaders/*.vsh $(INSTALL_DIR)/assets/game/shaders/; \
		if [ -d "sources/mods/optimum" ]; then rm -rf "$(INSTALL_DIR)/Mods/optimum" && mkdir -p "$(INSTALL_DIR)/Mods/optimum" && cp -a sources/mods/optimum/. "$(INSTALL_DIR)/Mods/optimum/"; fi; \
		if [ -d "sources/lang" ]; then for f in sources/lang/*.json; do [ -f "$$f" ] || continue; dst="$(INSTALL_DIR)/assets/game/lang/$$(basename $$f)"; [ -f "$$dst" ] || continue; python3 -c "import json,sys; s=json.load(open(sys.argv[1],encoding='utf-8-sig')); d=json.load(open(sys.argv[2],encoding='utf-8-sig')); d.update(s); json.dump(d,open(sys.argv[2],'w',encoding='utf-8'),ensure_ascii=False,indent='\t')" "$$f" "$$dst"; done; fi; \
	fi
	@echo "Deploy complete."

run: deploy ## Build, deploy, and launch client
	@echo "Launching Vintage Story client..."
	cd $(VANILLA_DIR) && dotnet Vintagestory.dll \
		--dataPath "$(DATA_PATH)" \
		$(if $(LOG_PATH),--logPath "$(LOG_PATH)") \
		$(if $(EXTRA_MOD_PATH),--addModPath "$(EXTRA_MOD_PATH)") \
		$(if $(EXTRA_ORIGIN),--addOrigin "$(EXTRA_ORIGIN)") \
		$(if $(CONNECT),-c "$(CONNECT)") \
		$(if $(OPEN_WORLD),-o "$(OPEN_WORLD)") \
		$(if $(filter run-creative,$(MAKECMDGOALS)),--rndWorld -p creativebuilding)

run-creative: deploy ## Launch straight into a new creative world
	cd $(VANILLA_DIR) && dotnet Vintagestory.dll \
		--dataPath "$(DATA_PATH)" \
		$(if $(LOG_PATH),--logPath "$(LOG_PATH)") \
		$(if $(EXTRA_MOD_PATH),--addModPath "$(EXTRA_MOD_PATH)") \
		--rndWorld -p creativebuilding

run-connect: deploy ## Launch and connect to a server (set CONNECT=ip:port)
	@if [ -z "$(CONNECT)" ]; then echo "Usage: make run-connect CONNECT=ip:port"; exit 1; fi
	cd $(VANILLA_DIR) && dotnet Vintagestory.dll \
		--dataPath "$(DATA_PATH)" \
		$(if $(LOG_PATH),--logPath "$(LOG_PATH)") \
		$(if $(EXTRA_MOD_PATH),--addModPath "$(EXTRA_MOD_PATH)") \
		-c "$(CONNECT)"

logs: ## Tail the client log
	@tail -f "$(DATA_PATH)/Logs/client-main.txt" 2>/dev/null || echo "No log file at $(DATA_PATH)/Logs/client-main.txt"

settings: ## Open client settings in editor
	@$${EDITOR:-nano} "$(DATA_PATH)/clientsettings.json"

test: build ## Run unit tests (separate from release build)
	dotnet test Optimum.Tests/Optimum.Tests.csproj -c Release --no-restore --verbosity quiet
	dotnet test Optimum.Launcher.Tests/Optimum.Launcher.Tests.csproj -c Release --no-restore --verbosity quiet

coverage: build ## Run tests with coverage, report per-assembly (see which % is Optimum's own code vs the vanilla donor)
	rm -rf .build/coverage
	dotnet test Optimum.Tests/Optimum.Tests.csproj -c Release --collect:"XPlat Code Coverage" --results-directory .build/coverage || echo "(test failures above do not block the coverage report)"
	dotnet test Optimum.Launcher.Tests/Optimum.Launcher.Tests.csproj -c Release --collect:"XPlat Code Coverage" --results-directory .build/coverage || echo "(test failures above do not block the coverage report)"
	reportgenerator -reports:".build/coverage/**/coverage.cobertura.xml" \
		-targetdir:.build/coverage/report -reporttypes:"Html;MarkdownSummary"
	@echo ""
	@echo "Per-assembly breakdown (donor assemblies like VintagestoryLib/VSSurvivalMod are"
	@echo "mostly vanilla; Optimum.Launcher/Optimum.Patcher/Optimum.Api.Contracts are ours):"
	@sed -n '/^# Coverage/,$$p' .build/coverage/report/Summary.md | grep -E '^\| \*\*'
	@echo ""
	@echo "Full report: .build/coverage/report/index.html"

mutate-launcher: ## Mutation-test Optimum.Launcher (dotnet-stryker; needs `dotnet tool install -g dotnet-stryker`)
	cd Optimum.Launcher && dotnet stryker

server-smoke: build ## Isolated dedicated-server smoke test (see docs/automated-testing.md)
	bash scripts/tests/run-server-smoke.sh --duration 20

bench-scaling: build ## Run the four scaling benchmarks as a regression guard
	dotnet run --project Optimum.Benchmarks -c Release -- \
		-f '*AnimBlockLOD*' '*DynamicLightCache*' '*EntityRenderDistCull*' '*ChiselLodRouting*' \
		-e json

FLIGHT_ARMS ?= /tmp/optimum-flight-arms
FLIGHT_ARGS ?=

bench-flight: ## Chunk streaming flight benchmark, vanilla vs this build, on a fresh seeded world (GPU, MangoHud)
	bash scripts/prepare-flight-arms.sh "$(FLIGHT_ARMS)"
	bash scripts/benchmark-chunk-flight.sh --arm vanilla="$(FLIGHT_ARMS)/vanilla" --arm optimum="$(FLIGHT_ARMS)/optimum" --mod-path "$(FLIGHT_ARMS)/mods" $(FLIGHT_ARGS)

bench-flight-test: ## Validate the chunk flight benchmark scripts without launching a client
	bash scripts/tests/chunk-flight-benchmark-test.sh

worldgen-benchmark-test: ## Validate precise worldgen benchmark fixtures and statistics
	bash scripts/tests/worldgen-benchmark-integrity-test.sh

worldgen-benchmark-smoke: build ## Run one short precise worldgen trial per treatment
	bash scripts/worldgen-benchmark-suite.sh --smoke

worldgen-benchmark: build ## Run the 12-trial precise worldgen release suite
	bash scripts/worldgen-benchmark-suite.sh

package: build ## Build every package this host can produce (Linux/macOS/Windows)
	bash scripts/package-all.sh --version $(VERSION)

package-overlay: build ## Package patch overlay and manifest for RiftLauncher
	bash scripts/package-overlay.sh --version $(VERSION)

package-linux: build ## Package Linux x64 (tar.gz)
	bash scripts/package-linux.sh --version $(VERSION)

package-appimage: build ## Package Linux x64 as AppImage (single executable)
	bash scripts/package-linux.sh --format appimage --version $(VERSION)

package-macos: build ## Package macOS (.dmg/.app); ARCH=arm64 or x64
	bash scripts/package-macos.sh --arch $(or $(ARCH),arm64) --version $(VERSION)

package-win: build ## Package Windows x64 (folder + zip); needs innoextract >= 1.11 off-Windows without package-client cache
	pwsh scripts/package.ps1 -Zip -Version $(VERSION) $(if $(CLIENT_ARCHIVE),-ClientArchive "$(CLIENT_ARCHIVE)")

# ---------------------------------------------------------------------------
# The Avalonia installer app (INSTALLER-PLAN.md). Independent of the game
# build: no bootstrap, no decompile.
# ---------------------------------------------------------------------------

INSTALLER_RID ?= linux-x64

installer-test: ## Build and test the installer projects (no bootstrap)
	dotnet test Optimum.Installer.slnf -c Release --nologo

installer-publish: ## Publish the installer app self-contained for INSTALLER_RID
	dotnet publish Optimum.Installer/Optimum.Installer.csproj -c Release \
		-r $(INSTALLER_RID) --self-contained -o dist/installer/$(INSTALLER_RID) --nologo

installer-pack: installer-publish ## Package the installer with Velopack for INSTALLER_RID
	dotnet tool restore
	dotnet vpk pack \
		--packId Optimum.Installer \
		--packVersion $(shell cat VERSION) \
		--packDir dist/installer/$(INSTALLER_RID) \
		--mainExe $(if $(filter win-x64,$(INSTALLER_RID)),Optimum.Installer.exe,Optimum.Installer) \
		--outputDir dist/installer/releases
