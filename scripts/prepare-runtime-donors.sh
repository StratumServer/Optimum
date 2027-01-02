#!/usr/bin/env bash
set -eu
if (set -o pipefail 2>/dev/null); then
    set -o pipefail
fi

unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_COMMON_DIR GIT_PREFIX

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$script_dir/.." && pwd)"
vanilla_dir="${VANILLA_DIR:-$repo_root/.vanilla/win-x64/vintagestory}"
vanilla_parent="$(cd -- "$vanilla_dir/.." && pwd)"
runtime_donor_dir="${RUNTIME_DONOR_DIR:-$vanilla_parent/runtime-donors}"
configuration="${CONFIGURATION:-Release}"
runtime_root="$repo_root/.build/runtime-donors"

# Resolve dotnet the same way the PowerShell mirror does: prefer one on PATH,
# then fall back to the user-profile install at ~/.dotnet. The installer and
# bootstrap can place the SDK under $HOME/.dotnet without adding it to PATH, so
# a bare "dotnet" call from here found no SDK and the donor build died with
# "No .NET SDKs were found" (issue #90). When the resolved dotnet lives in the
# profile install, DOTNET_ROOT has to point at it so the host discovers the SDK
# there.
#
# Issue #105: a PATH dotnet that exists but has no SDK installed causes the
# script to accept it immediately without checking whether any SDK is visible.
#
# Issue #138: a PATH dotnet with SDKs that cannot resolve the repository
# global.json (for example, only SDK 9 is installed when 10.0.100 is pinned)
# must not be accepted over a user-profile candidate that has the required SDK.
dotnet_resolves_global_json() {
    local exe="$1"
    local repo_dir="$2"
    [[ -x "$exe" ]] || return 1

    local dotnet_dir
    dotnet_dir="$(cd -- "$(dirname -- "$exe")" && pwd)"
    local old_dotnet_root="${DOTNET_ROOT:-}"
    export DOTNET_ROOT="$dotnet_dir"

    # 1. Evaluate global.json directly via dotnet --version inside repo_dir.
    local version_output
    if version_output="$(cd "$repo_dir" && "$exe" --version 2>/dev/null)" && [[ -n "$version_output" ]]; then
        if [[ -n "$old_dotnet_root" ]]; then
            export DOTNET_ROOT="$old_dotnet_root"
        else
            unset DOTNET_ROOT
        fi
        return 0
    fi

    # 2. Fallback for mock environments: inspect --list-sdks for a matching major line.
    local required_major="10"
    local global_json="$repo_dir/global.json"
    if [[ -f "$global_json" ]]; then
        local parsed_major
        parsed_major="$(python3 -c "import json; print(json.load(open('$global_json'))['sdk']['version'].split('.')[0])" 2>/dev/null || true)"
        if [[ -n "$parsed_major" ]]; then
            required_major="$parsed_major"
        fi
    fi

    local sdks
    sdks="$("$exe" --list-sdks 2>/dev/null || true)"

    if [[ -n "$old_dotnet_root" ]]; then
        export DOTNET_ROOT="$old_dotnet_root"
    else
        unset DOTNET_ROOT
    fi

    if [[ -n "$sdks" ]] && echo "$sdks" | grep -qE "^${required_major}\."; then
        return 0
    fi

    return 1
}

dotnet_has_sdk() {
    dotnet_resolves_global_json "$1" "$repo_root"
}

dotnet_cmd=""
profile_dotnet="$HOME/.dotnet/dotnet"
if command -v dotnet >/dev/null 2>&1 && dotnet_resolves_global_json "$(command -v dotnet)" "$repo_root"; then
    dotnet_cmd="$(command -v dotnet)"
elif [[ -x "$profile_dotnet" ]] && dotnet_resolves_global_json "$profile_dotnet" "$repo_root"; then
    dotnet_cmd="$profile_dotnet"
else
    # Neither candidate resolved global.json.
    required_sdk="10.0.100"
    global_json="$repo_root/global.json"
    if [[ -f "$global_json" ]]; then
        parsed_sdk="$(python3 -c "import json; print(json.load(open('$global_json'))['sdk']['version'])" 2>/dev/null || true)"
        if [[ -n "$parsed_sdk" ]]; then
            required_sdk="$parsed_sdk"
        fi
    fi

    if command -v dotnet >/dev/null 2>&1; then
        path_dotnet="$(command -v dotnet)"
        sdks="$("$path_dotnet" --list-sdks 2>/dev/null || true)"
        sdk_list="$(echo "$sdks" | tr '\n' '; ' | sed 's/; $//')"
        [[ -z "$sdk_list" ]] && sdk_list="none"
        echo "Incompatible .NET SDK candidate: $path_dotnet (installed: $sdk_list). Required SDK: $required_sdk (from global.json). Install the required .NET SDK or run scripts/bootstrap.sh first." >&2
    elif [[ -x "$profile_dotnet" ]]; then
        sdks="$("$profile_dotnet" --list-sdks 2>/dev/null || true)"
        sdk_list="$(echo "$sdks" | tr '\n' '; ' | sed 's/; $//')"
        [[ -z "$sdk_list" ]] && sdk_list="none"
        echo "Incompatible .NET SDK candidate: $profile_dotnet (installed: $sdk_list). Required SDK: $required_sdk (from global.json). Install the required .NET SDK or run scripts/bootstrap.sh first." >&2
    else
        echo "dotnet is required. Install .NET SDK $required_sdk or run scripts/bootstrap.sh first." >&2
    fi
    exit 1
fi
dotnet_dir="$(cd -- "$(dirname -- "$dotnet_cmd")" && pwd)"
if [[ "$dotnet_dir" == "$HOME/.dotnet" ]]; then
    export DOTNET_ROOT="$dotnet_dir"
fi

contracts_dll="$repo_root/bin/$configuration/net10.0/Optimum.Api.Contracts.dll"
game_content_dll="$repo_root/bin/$configuration/net10.0/Optimum.GameContent.dll"
api_dll="$repo_root/bin/$configuration/net10.0/VintagestoryAPI.dll"

hash_files() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$@"
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 "$@"
    else
        echo "sha256sum or shasum is required for runtime donor validation." >&2
        exit 1
    fi
}

check_manifest() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum --check --status runtime-donor-manifest.sha256
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 --check runtime-donor-manifest.sha256 >/dev/null
    else
        echo "sha256sum or shasum is required for runtime donor validation." >&2
        return 1
    fi
}

normalize_lf() {
    find "$1" -type f -name '*.patch' -print0 |
        while IFS= read -r -d '' file; do perl -0pi -e 's/\r\n/\n/g; s/\r/\n/g' "$file"; done
}

# Escapes a filesystem path for safe use as XML element text (e.g. inside
# <HintPath>). Install paths are user-controlled and may contain characters
# like '&' that are otherwise invalid XML and break MSBuild parsing.
xml_escape() {
    printf '%s' "$1" | sed -e 's/&/\&amp;/g' -e 's/</\&lt;/g' -e 's/>/\&gt;/g'
}

# Converts a path to the platform-native form MSBuild can resolve.
# On Git Bash / MINGW (cygpath available), converts /d/a/... to D:\a\...
# On Linux/macOS, returns the input unchanged.
native_path() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -w "$1"
    else
        printf '%s' "$1"
    fi
}

normalize_lf "$repo_root/patches/runtime"

dotnet_tools_dir="${DOTNET_TOOLS_DIR:-$HOME/.dotnet/tools}"
if [[ -x "$dotnet_tools_dir/ilspycmd" ]]; then
    export PATH="$dotnet_tools_dir:$PATH"
fi
if ! command -v ilspycmd >/dev/null 2>&1; then
    echo "ilspycmd is required. Run scripts/bootstrap.sh first." >&2
    exit 1
fi

for required in \
    "$runtime_donor_dir/VintagestoryAPI.dll" \
    "$runtime_donor_dir/Mods/VSEssentials.dll" \
    "$runtime_donor_dir/Mods/VSEssentials.pdb" \
    "$runtime_donor_dir/Mods/VSCreativeMod.dll" \
    "$runtime_donor_dir/Mods/VSSurvivalMod.dll" \
    "$runtime_donor_dir/Mods/VSSurvivalMod.pdb" \
    "$runtime_donor_dir/runtime-donor-version.txt" \
    "$runtime_donor_dir/runtime-donor-manifest.sha256" \
    "$api_dll" \
    "$contracts_dll" \
    "$game_content_dll"; do
    if [[ ! -f "$required" ]]; then
        echo "Required runtime-donor input not found: $required" >&2
        exit 1
    fi
done

if ! (
    cd "$runtime_donor_dir"
    manifest_paths="$(sed -E 's/^[0-9a-fA-F]{64}[[:space:]]{2}//' runtime-donor-manifest.sha256 | sort)"
    actual_paths="$(find . -type f -not -name 'runtime-donor-manifest.sha256' -print | sort)"
    [[ "$manifest_paths" == "$actual_paths" ]]
    check_manifest
    live_version_file="$(find "$vanilla_dir/assets" -maxdepth 1 -name 'version-*.txt' -print 2>/dev/null | head -n 1 || true)"
    live_version="${live_version_file##*/}"
    snapshot_version="$(tr -d '\r\n' < runtime-donor-version.txt)"
    [[ -n "$live_version" && "$live_version" == "$snapshot_version" ]]
); then
    echo "Runtime donor snapshot failed integrity validation: $runtime_donor_dir" >&2
    echo "Run scripts/bootstrap.sh --refresh to recreate the vanilla snapshot." >&2
    exit 1
fi
if cmp -s "$api_dll" "$runtime_donor_dir/VintagestoryAPI.dll"; then
    echo "Compiled VintagestoryAPI.dll matches the vanilla snapshot; rebuild the patched API before donor validation." >&2
    exit 1
fi

# This directory contains generated source only. It is reconstructed from the
# protected vanilla runtime-donor snapshot.
rm -rf -- "$runtime_root"
mkdir -p "$runtime_root"

decompile_mod() {
    local project="$1"
    local assembly="$2"
    local output="$runtime_root/$project"

    echo "Decompiling exact $project runtime donor..."
    local -a reference_args=()
    local reference_dir
    for reference_dir in "$repo_root/bin/$configuration/net10.0" "$runtime_donor_dir" "$runtime_donor_dir/Lib" "$runtime_donor_dir/Mods"; do
        if [[ -d "$reference_dir" ]]; then
            reference_args+=(--referencepath "$reference_dir")
        else
            echo "WARNING: Vanilla reference directory not found: $reference_dir" >&2
        fi
    done

    local project_file
    local attempt
    local err_file
    err_file="$(mktemp)"
    for attempt in 1 2 3; do
        rm -rf -- "$output"
        if ! ilspycmd \
            --project \
            --disable-updatecheck \
            --nested-directories \
            "${reference_args[@]}" \
            --outputdir "$output" \
            "$assembly" >/dev/null 2>"$err_file"; then
            :
        fi
        project_file="$(find "$output" -maxdepth 1 -name '*.csproj' -size +0c -print 2>/dev/null | head -n 1)"
        if [[ -n "$project_file" ]]; then
            break
        fi
        echo "ilspycmd produced an incomplete $project project, retrying ($attempt/3)..." >&2
    done
    if [[ -z "${project_file:-}" ]]; then
        if [[ -s "$err_file" ]]; then
            grep -viE "not using the latest version" "$err_file" >&2 || true
        fi
        rm -f "$err_file"
        echo "ilspycmd did not create a usable project for $project." >&2
        exit 1
    fi
    rm -f "$err_file"

    # ILSpy writes a repository-relative placeholder path and currently emits
    # the next language-version number. Runtime donors are ignored build
    # artifacts, so resolve references to the selected owned client and use
    # the compiler's supported preview mode.
    local vanilla_win_path="$vanilla_dir"
    if command -v cygpath >/dev/null 2>&1; then
        vanilla_win_path="$(cygpath -w "$vanilla_dir")"
    fi
    local native_donor_root
    native_donor_root="$(native_path "$runtime_donor_dir/")"
    RUNTIME_DONOR_HINT_ROOT="$(xml_escape "$native_donor_root")" \
    VANILLA_DIR_ESC="$(xml_escape "$vanilla_dir/")" \
    VANILLA_WIN_PATH="$(xml_escape "$vanilla_win_path")" perl -0pi -e '
        my $root = $ENV{RUNTIME_DONOR_HINT_ROOT};
        # Relative path produced by ilspycmd on Linux/macOS
        s#<HintPath>\.vanilla/win-x64/vintagestory/#<HintPath>${root}#g;
        # Unix-style absolute path (Git Bash MINGW)
        (my $vanilla_fwd = $ENV{VANILLA_DIR_ESC}) =~ s/\\/\//g;
        s#<HintPath>\Q${vanilla_fwd}\E/#<HintPath>${root}#gi;
        s#<HintPath>\Q${vanilla_fwd}\E\\#<HintPath>${root}#gi;
        # Windows-style absolute path from cygpath -w (D:\a\...\vintagestory)
        my $win = $ENV{VANILLA_WIN_PATH};
        if ($win) {
            (my $win_fwd = $win) =~ s/\\/\//g;
            (my $win_bwd = $win) =~ s/\//\\/g;
            s#<HintPath>\Q${win_fwd}\E[/\\]#<HintPath>${root}#gi;
            s#<HintPath>\Q${win_bwd}\E[/\\]#<HintPath>${root}#gi;
        }
        s#<LangVersion>\d+\.\d+</LangVersion>#<LangVersion>preview</LangVersion>#g;
        s#</PropertyGroup>#  <Nullable>disable</Nullable>\n    <NoWarn>\$(NoWarn);0618;8632;0420;0649;0169;9193;9113</NoWarn>\n  </PropertyGroup>#;
        s#</PropertyGroup>#</PropertyGroup>\n  <ItemGroup>\n    <FrameworkReference Include="Microsoft.NETCore.App" />\n  </ItemGroup>#
            unless /<FrameworkReference\s+Include="Microsoft\.NETCore\.App"/;
    ' "$project_file"
}

decompile_mod \
    "VSEssentials" \
    "$runtime_donor_dir/Mods/VSEssentials.dll"
decompile_mod \
    "VSSurvivalMod" \
    "$runtime_donor_dir/Mods/VSSurvivalMod.dll"

add_reference() {
    local project_file="$1"
    local include="$2"
    local hint_path="$3"
    PROJECT_INCLUDE="$include" PROJECT_HINT_PATH="$(xml_escape "$hint_path")" perl -0pi -e '
        s#<ItemGroup>#<ItemGroup>\n    <Reference Include="$ENV{PROJECT_INCLUDE}">\n      <HintPath>$ENV{PROJECT_HINT_PATH}</HintPath>\n      <Private>false</Private>\n    </Reference>#;
    ' "$project_file"
}

set_reference_hint_path() {
    local project_file="$1"
    local include="$2"
    local hint_path="$3"
    PROJECT_INCLUDE="$include" PROJECT_HINT_PATH="$(xml_escape "$hint_path")" perl -0pi -e '
        s#<Reference Include="$ENV{PROJECT_INCLUDE}"(?:\s*/>|>.*?</Reference>)#<Reference Include="$ENV{PROJECT_INCLUDE}">\n      <HintPath>$ENV{PROJECT_HINT_PATH}</HintPath>\n      <Private>false</Private>\n    </Reference>#s;
    ' "$project_file"
}

exclude_compile_items() {
    local project_file="$1"
    shift
    local item
    local removes=$'<ItemGroup Label="Runtime donor excludes">\n'
    for item in "$@"; do
        removes+="    <Compile Remove=\"$item\" />"$'\n'
    done
    removes+=$'</ItemGroup>\n'
    RUNTIME_COMPILE_REMOVES="$removes" perl -0pi -e '
        s#</Project>#$ENV{RUNTIME_COMPILE_REMOVES}</Project># if index($_, "Runtime donor excludes") < 0;
    ' "$project_file"
}

essentials_project="$(find "$runtime_root/VSEssentials" -maxdepth 1 -name '*.csproj' -print 2>/dev/null | head -n 1)"
survival_project="$(find "$runtime_root/VSSurvivalMod" -maxdepth 1 -name '*.csproj' -print 2>/dev/null | head -n 1)"

# On Windows (Git Bash), HintPaths must use native Windows paths for MSBuild.
native_contracts_dll="$(native_path "$contracts_dll")"
native_game_content_dll="$(native_path "$game_content_dll")"
native_api_dll="$(native_path "$api_dll")"
native_runtime_donor_dir="$(native_path "$runtime_donor_dir")"

add_reference "$essentials_project" "Optimum.Api.Contracts" "$native_contracts_dll"
add_reference "$essentials_project" "Optimum.GameContent" "$native_game_content_dll"
add_reference "$survival_project" "Optimum.Api.Contracts" "$native_contracts_dll"
set_reference_hint_path "$essentials_project" "VintagestoryAPI" "$native_api_dll"
set_reference_hint_path "$survival_project" "VintagestoryAPI" "$native_api_dll"
set_reference_hint_path \
    "$survival_project" \
    "VSCreativeMod" \
    "$(native_path "$runtime_donor_dir/Mods/VSCreativeMod.dll")"
exclude_compile_items "$survival_project" \
    "Vintagestory/GameContent/ModSystemVillagerDebug.cs" \
    "Vintagestory/ServerMods/ChiselBlockBulkSetMaterial.cs" \
    "Vintagestory/ServerMods/UpgradeTasks.cs"

resolve_references() {
    local project_file="$1"
    local output_root="$repo_root/bin/$configuration/net10.0"
    local native_output_root="$(native_path "$output_root")"
    local native_donor_dir="$(native_path "$runtime_donor_dir")"
    PROJECT_DIR="$(dirname "$project_file")" OUTPUT_ROOT="$output_root" NATIVE_OUTPUT_ROOT="$native_output_root" RUNTIME_DONOR_DIR="$runtime_donor_dir" NATIVE_DONOR_DIR="$native_donor_dir" perl -0pi -e '
        my @dirs = ($ENV{OUTPUT_ROOT}, "$ENV{RUNTIME_DONOR_DIR}/Lib", $ENV{RUNTIME_DONOR_DIR}, "$ENV{RUNTIME_DONOR_DIR}/Mods");
        my @native_dirs = ($ENV{NATIVE_OUTPUT_ROOT}, "$ENV{NATIVE_DONOR_DIR}/Lib", $ENV{NATIVE_DONOR_DIR}, "$ENV{NATIVE_DONOR_DIR}/Mods");
        my $project_dir = $ENV{PROJECT_DIR};
        # On Windows the native dir uses backslash; normalise to forward for joining
        for my $nd (@native_dirs) { $nd =~ s#\\#/#g; }
        sub xml_escape {
            my $s = shift;
            $s =~ s/&/&amp;/g;
            $s =~ s/</&lt;/g;
            $s =~ s/>/&gt;/g;
            return $s;
        }
        sub native_hint {
            my ($unix_path) = @_;
            # Replace each probe-dir prefix with the corresponding native dir
            for my $i (0..$#dirs) {
                my $d = $dirs[$i];
                if (index($unix_path, $d) == 0) {
                    my $rest = substr($unix_path, length($d));
                    return $native_dirs[$i] . $rest;
                }
            }
            return $unix_path;
        }
        # Pass 1: Self-closing references without HintPath
        s{<Reference Include="([^"]+)"\s*/>}{
            my $name = $1;
            my $found = "";
            for my $dir (@dirs) {
                my $probe = "$dir/$name.dll";
                if (-f $probe) {
                    $found = $probe;
                    last;
                }
            }
            if ($found) {
                my $hint = native_hint($found);
                qq{<Reference Include="$name">\n      <HintPath>} . xml_escape($hint) . qq{</HintPath>\n      <Private>false</Private>\n    </Reference>};
            } elsif ($name =~ m{^(?:System\.|Microsoft\.|mscorlib(?:,|$)|netstandard(?:,|$)|WindowsBase(?:,|$))}) {
                "";
            } else {
                qq{<Reference Include="$name" />};
            }
        }ge;
        # Pass 2: References with HintPath that does not exist on disk
        s{<Reference Include="([^"]+)">\s*<HintPath>([^<]+)</HintPath>\s*(?:<Private>[^<]+</Private>\s*)?</Reference>}{
            my $name = $1;
            my $hint = $2;
            my $found = "";
            for my $dir (@dirs) {
                my $probe = "$dir/$name.dll";
                if (-f $probe) {
                    $found = $probe;
                    last;
                }
            }
            if ($found) {
                my $native = native_hint($found);
                qq{<Reference Include="$name">\n      <HintPath>} . xml_escape($native) . qq{</HintPath>\n      <Private>false</Private>\n    </Reference>};
            } else {
                my $norm_hint = $hint;
                $norm_hint =~ s#\\#/#g;
                my $full_hint = ($norm_hint =~ m{^/}) ? $norm_hint : "$project_dir/$norm_hint";
                if (-f $full_hint && $hint !~ m{Microsoft\.NET[\\/]Framework}i) {
                    qq{<Reference Include="$name">\n      <HintPath>$hint</HintPath>\n    </Reference>};
                } elsif ($name =~ m{^(?:System\.|Microsoft\.|mscorlib(?:,|$)|netstandard(?:,|$)|WindowsBase(?:,|$))}) {
                    "";
                } else {
                    qq{<Reference Include="$name">\n      <HintPath>$hint</HintPath>\n    </Reference>};
                }
            }
        }ge;
    ' "$project_file"
}
resolve_references "$essentials_project"
resolve_references "$survival_project"

if command -v perl >/dev/null 2>&1; then
    find "$runtime_root" -type f \( -name '*.cs' -o -name '*.csproj' \) -exec perl -pi -e 's/\r\n/\n/g' {} +
    # ILSpy 11 decompiler artifacts on VS 1.23.0-rc.1 VSSurvivalMod:
    # 1. C# required JsonItemStack.Code emitted as a post-ctor assignment instead of an object initializer.
    # 2. Ref-ternary compound assignment emitted without parens around the ternary.
    # 3. ValueTuple element names lost inside MechanicalPowerMod LINQ orderby.
    find "$runtime_root/VSSurvivalMod" -type f -name '*.cs' -exec perl -0pi -e '
        s/(\bJsonItemStack\s+(\w+)\s*=\s*new\s+JsonItemStack\(\));\s*\n([ \t]*)\2\.Code\s*=\s*([^;]+);/$1 { Code = $4 };/g;
        s/^([ \t]*)([^\n;?]+\s*\?\s*ref\s+[^\n:]+:\s*ref\s+[^\n+]+)\s*\+=\s*([^;]+);/$1($2) += $3;/mg;
        s/orderby\s+start\.Powered\s+descending,\s*start\.Path\s*!=\s*null,\s*start\.Depth/orderby start.Item3 descending, start.Item5 != null, start.Item4/g;
    ' {} +
fi

"$repo_root/scripts/runtime-donor-patch-gate.sh" "$repo_root" ".build/runtime-donors"
eligible_projects=(VSEssentials VSSurvivalMod)

# Optimum-owned new types are source overlays, not decompiled game source.
if [[ " ${eligible_projects[*]} " == *" VSEssentials "* ]]; then
    cp -f \
        "$repo_root/sources/VSEssentials/Systems/OptimumStatus.cs" \
        "$runtime_root/VSEssentials/Vintagestory/GameContent/OptimumStatusModSystem.cs"
    cp -f \
        "$repo_root/sources/VSEssentials/Entity/Behavior/SelectionBoxRayBounds.cs" \
        "$runtime_root/VSEssentials/Vintagestory/GameContent/SelectionBoxRayBounds.cs"
fi
if [[ " ${eligible_projects[*]} " == *" VSSurvivalMod "* ]]; then
    cp -f \
        "$repo_root/sources/VSSurvivalMod/BlockEntityRenderer/CrucibleInFirepitRenderer.cs" \
        "$runtime_root/VSSurvivalMod/Vintagestory/GameContent/CrucibleInFirepitRenderer.cs"
    cp -f \
        "$repo_root/sources/VSSurvivalMod/Lore/Village/OptimumOutfitShapeCache.cs" \
        "$runtime_root/VSSurvivalMod/Vintagestory/GameContent/OptimumOutfitShapeCache.cs"
    cp -f \
        "$repo_root/sources/VSSurvivalMod/Lore/Village/OptimumOutfitAnimatorCache.cs" \
        "$runtime_root/VSSurvivalMod/Vintagestory/GameContent/OptimumOutfitAnimatorCache.cs"
    cp -f \
        "$repo_root/sources/VSSurvivalMod/Lore/Village/OptimumOutfitTexturePrewarmer.cs" \
        "$runtime_root/VSSurvivalMod/Vintagestory/GameContent/OptimumOutfitTexturePrewarmer.cs"
fi

echo "Building exact runtime donors..."
unset Platform
build_errors=""
if [[ " ${eligible_projects[*]} " == *" VSEssentials "* ]]; then
    echo "  Building VSEssentials..."
    if ! "$dotnet_cmd" build "$essentials_project" -c "$configuration" --nologo; then
        build_errors="${build_errors}VSEssentials "
    fi
fi
if [[ " ${eligible_projects[*]} " == *" VSSurvivalMod "* ]]; then
    echo "  Building VSSurvivalMod..."
    if ! "$dotnet_cmd" build "$survival_project" -c "$configuration" --nologo; then
        build_errors="${build_errors}VSSurvivalMod "
    fi
fi

if [[ -n "$build_errors" ]]; then
    echo "Runtime donor build failed: ${build_errors}" >&2
    exit 1
fi

if [[ "${#eligible_projects[@]}" == "0" ]]; then
    echo "No runtime donors passed the compatibility gate." >&2
    exit 1
fi

printf 'Runtime donors ready for:'
printf ' %s' "${eligible_projects[@]}"
printf '\n'
