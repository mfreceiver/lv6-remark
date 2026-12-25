#!/usr/bin/env bash
set -euo pipefail

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
project="$root/src/Lv6.Remark.App/Lv6.Remark.App.csproj"
output="$root/dist"
runtime=$(<"$root/build/runtime-version.txt")
with_symbols=false
dry_run=false

while (($#)); do
    case "$1" in
        --with-symbols) with_symbols=true ;;
        --dry-run) dry_run=true ;;
        --output)
            if (($# < 2)); then
                echo "--output 需要目录。" >&2
                exit 2
            fi
            output=$2
            shift
            ;;
        --help|-h)
            echo "用法：build/publish.sh [--output 目录] [--with-symbols] [--dry-run]"
            echo "默认产出 Windows 应用包和 Linux、Windows x64 的 ftif2tif、lv6-remark-cli 包；--with-symbols 额外产出调试符号包。"
            exit 0
            ;;
        *) echo "未知参数：$1" >&2; exit 2 ;;
    esac
    shift
done

common=(-c Release -r win-x64 -p:Platform=x64 "-p:RuntimeFrameworkVersion=$runtime" -p:RollForward=LatestPatch)
args=(publish "$project" "${common[@]}" --self-contained false
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false
    -p:DebugType=portable -p:DebugSymbols=true)
version=$(dotnet msbuild "$project" -nologo -getProperty:Version -p:Platform=x64)
if [[ ! $version =~ ^[0-9][A-Za-z0-9.+-]*$ ]]; then
    echo "无效的发布版本：$version" >&2
    exit 1
fi

package="lv6-remark-$version-win-x64"

archives=("$package.zip")
symbol_arg=()
if "$with_symbols"; then
    archives+=("$package-symbols.zip")
    symbol_arg=(--with-symbols)
fi

for rid in linux-x64 win-x64; do
    for tool in ftif2tif cli; do
        name="lv6-remark-$tool-$version-$rid"
        archives+=("$name.zip")
        if "$with_symbols"; then archives+=("$name-symbols.zip"); fi
    done
done

publish_cli() {
    local rid
    for rid in linux-x64 win-x64; do
        local command=(dotnet publish "$root/cli/ftif2tif.cs" -c Release -r "$rid" -p:Platform=x64
            "-p:Version=$version" "-p:RuntimeFrameworkVersion=$runtime" -p:RollForward=LatestPatch
            --self-contained false -o "$1/$rid")
        local editor=(dotnet publish "$root/cli/lv6-remark-cli.cs" -c Release -r "$rid" -p:Platform=x64
            "-p:Version=$version" "-p:RuntimeFrameworkVersion=$runtime" -p:RollForward=LatestPatch
            --self-contained false -o "$1/cli-$rid")
        if "$dry_run"; then
            printf '%q ' "${editor[@]}"
            printf '\n'
            printf '%q ' "${command[@]}"
            printf '\n'
        else
            "${command[@]}"
            "${editor[@]}"
        fi
    done
}

if "$dry_run"; then
    printf '%q ' dotnet "${args[@]}" --artifacts-path '<临时发布目录>/build' -o '<临时发布目录>/app'
    printf '\n'
    publish_cli '<临时发布目录>'
    printf '%s\n' "${archives[@]/#/$output/}"
    exit 0
fi

mkdir -p -- "$output"
output=$(cd -- "$output" && pwd)
stage=$(mktemp -d "$output/.publish.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT

# 单文件分析器会改写引用工程的 GeneratedMSBuildEditorConfig，必须与门禁审计的 obj 隔离。
dotnet "${args[@]}" --artifacts-path "$stage/build" -o "$stage/app"
publish_cli "$stage"
python3 "$root/build/package-release.py" "$stage" "$root" "$package" "$runtime" "${symbol_arg[@]}"
DOTNET_ROOT="$(dirname "$(realpath "$(command -v dotnet)")")" \
    dotnet run --file "$root/cli/test-export.cs" -- "$stage"
python3 "$root/cli/test-cli.py" "$stage"
for archive in "${archives[@]}"; do
    if [[ ! -f "$stage/$archive" || -L "$output/$archive" ||
          ( -e "$output/$archive" && ! -f "$output/$archive" ) ]]; then
        echo "发布源或目标不是普通文件：$archive" >&2
        exit 1
    fi
    if [[ -f "$output/$archive" ]]; then
        ln -- "$output/$archive" "$stage/$archive.previous"
    fi
done
installed=()
for archive in "${archives[@]}"; do
    if ! mv -fT -- "$stage/$archive" "$output/$archive"; then
        rollback_failed=false
        for previous in "${installed[@]}"; do
            if [[ -f "$stage/$previous.previous" ]]; then
                mv -fT -- "$stage/$previous.previous" "$output/$previous" || rollback_failed=true
            else
                rm -f -- "$output/$previous" || rollback_failed=true
            fi
        done
        if "$rollback_failed"; then
            trap - EXIT
            echo "回滚失败，请保留暂存目录：$stage" >&2
        fi
        exit 1
    fi
    installed+=("$archive")
done
