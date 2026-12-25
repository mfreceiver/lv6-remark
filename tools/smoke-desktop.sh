#!/usr/bin/env bash
set -euo pipefail

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
app="$root/src/Lv6.Remark.App/bin/x64/Release/net10.0/lv6-remark.dll"
native="$root/tests/Lv6.Remark.Tests/bin/x64/Release/net10.0/runtimes/linux-x64/native"
results=${1:-"$root/artifacts/desktop-smoke"}
mkdir -p -- "$results"
results=$(cd -- "$results" && pwd)
if [[ -z ${DISPLAY:-} || ! -f $app || ! -f $native/libSkiaSharp.so ]]; then
    echo "请先构建 Release，再在 X11 中运行或用 xvfb-run 启动脚本。" >&2
    exit 2
fi
for command in openbox xdotool wmctrl; do
    command -v "$command" >/dev/null || { echo "需要 $command" >&2; exit 2; }
done

app_pid=
wm_pid=
stage=$(mktemp -d)
cleanup() {
    if [[ -n $app_pid ]]; then
        kill -KILL "$app_pid" 2>/dev/null || true
        wait "$app_pid" 2>/dev/null || true
    fi
    if [[ -n $wm_pid ]]; then
        kill "$wm_pid" 2>/dev/null || true
        wait "$wm_pid" 2>/dev/null || true
    fi
    if [[ -d $stage/logs ]]; then
        mkdir -p -- "$results/logs"
        cp -R -- "$stage/logs/." "$results/logs/"
    fi
    rm -rf -- "$stage"
}
trap cleanup EXIT

# 隔离程序目录，便携设置和日志留在本轮烟测目录。
cp -R -- "$(dirname -- "$app")/." "$stage/"
app="$stage/lv6-remark.dll"
python3 - "$results/中文 样张.png" <<'PY'
from PIL import Image
import sys
Image.new("RGB", (64, 48), "#497bc2").save(sys.argv[1])
PY

openbox --sm-disable >"$results/openbox.txt" 2>&1 &
wm_pid=$!
for ((i = 0; i < 50; i++)); do
    if wmctrl -m >/dev/null 2>&1; then break; fi
    sleep 0.1
done
wmctrl -m >/dev/null

run_case() {
    local case_name=$1 window= window_title= expected_title
    shift
    expected_title=${1:-}
    expected_title=${expected_title##*/}
    LD_LIBRARY_PATH="$native${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}" \
        dotnet "$app" "$@" >"$results/$case_name.txt" 2>&1 &
    app_pid=$!

    for ((i = 0; i < 100; i++)); do
        window=$(xdotool search --onlyvisible --pid "$app_pid" 2>/dev/null | sed -n '1p') || true
        if [[ -n $window ]]; then
            window_title=$(xdotool getwindowname "$window" 2>/dev/null) || true
            if [[ -n $window_title && $window_title == *"$expected_title"* ]]; then break; fi
        fi
        if ! kill -0 "$app_pid" 2>/dev/null; then break; fi
        sleep 0.1
    done
    if [[ -z $window || -z $window_title || $window_title != *"$expected_title"* ]]; then
        echo "$case_name 未显示预期标题：${expected_title:-有标题的主窗口}。实际为：$window_title" >&2
        echo "进程输出在 $results/$case_name.txt" >&2
        return 1
    fi

    printf '%s\n' "$window_title" > "$results/$case_name.title.txt"
    wmctrl -i -c "$(printf '%#x' "$window")"
    for ((i = 0; i < 100; i++)); do
        if ! kill -0 "$app_pid" 2>/dev/null; then
            local status=0
            wait "$app_pid" || status=$?
            app_pid=
            if ((status != 0)); then
                echo "$case_name 退出码为 $status" >&2
                return "$status"
            fi
            return
        fi
        sleep 0.1
    done

    echo "$case_name 关闭超时，参见 $results/$case_name.txt" >&2
    return 1
}

run_case no-args
run_case image-path "$results/中文 样张.png"
printf '桌面启动和关闭通过。记录在 %s\n' "$results"
