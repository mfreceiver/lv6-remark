#!/usr/bin/env bash
# 运行两个测试工程，把证据（dotnet --info、还原与构建日志、TRX、各套件输出）写入结果目录。
# 统一门禁 build/check.sh 先行构建后以 --no-build 调用本脚本；用法见 build/test.sh --help。
set -euo pipefail

# 测试临时目录固定落在 /tmp，不继承调用方的 TMPDIR，保证测试结果一致。
export TMPDIR=/tmp

# 还原、构建与测试摘要固定用英文：门禁按英文摘要核对 0 Warning(s) / 0 Error(s)，不受调用方语言影响。
export DOTNET_CLI_UI_LANGUAGE=en

# 本项目不使用外部快照基线；仍拒绝 UPDATE_SNAPSHOTS，避免旧工作流误触。
if [[ -n "${UPDATE_SNAPSHOTS:-}" ]]; then
    echo "build/test.sh：拒绝运行——检测到 UPDATE_SNAPSHOTS=\"$UPDATE_SNAPSHOTS\"（本项目不使用外部快照基线）" >&2
    exit 2
fi
unset UPDATE_SNAPSHOTS

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
cd "$root"

usage() {
    cat <<'EOF'
用法：build/test.sh [--coverage [--coverage-dir <目录>]] [--no-build] [--filter "表达式"] [结果目录]

  --coverage            用 build/coverage.runsettings 采集 XPlat Code Coverage（Cobertura 和 JSON），
                        写入 <覆盖率目录>/<套件>.cobertura.xml 和 <套件>.json；两种各一份，
                        数字只来自本次运行。
  --coverage-dir <目录> 覆盖率目录，默认 artifacts/coverage；也可写成 --coverage-dir=<目录>。
                        相对路径以仓库根为准。取值不能为空，也不能以 - 开头。
  --no-build            跳过还原与构建，直接运行现有 Release x64 产物
                        （不更新 dotnet-info.txt、restore.txt、build.txt）。
  --filter "表达式"     VSTest 筛选表达式，只作用于 Lv6.Remark.Tests；Lv6.Remark.Tiff.Tests 始终全量。
                        也可写成 --filter=<表达式>；取值不能为空，也不能以 - 开头。
  --fast-shards 类名…   门禁专用，须紧跟 --no-build 结果目录，独占剩余参数，与筛选和覆盖率互斥。
  结果目录              默认 artifacts/test；TRX 固定命名为 <套件>.trx，相对路径以仓库根为准。
                        只能指定一个，不能为空；禁止指向门禁专用目录 artifacts/check/。

每个套件的 VSTest 结果目录是它在结果目录下独享的临时子目录 .vstest-<套件>.<pid>.xxxxxxxx，运行结束即删除；
取回本次运行的 <套件>.trx、覆盖率文件以及挂起时的测试序列附件。不带 --coverage-dir 与结果目录的
独立运行写 artifacts/coverage 与 artifacts/test，这是共享目录，后跑的覆盖先跑的；统一门禁 build/check.sh
用自己的 artifacts/check/，互不相干。

工作区锁：整个脚本（含还原、构建与测试）在 artifacts/.workspace.lock 的排他锁下运行。同一工作区里另一轮
build/check.sh 或 build/test.sh 正在运行时，先等它结束再开始。带 --coverage 时 Coverlet 会把插桩后的模块
写回测试输出目录、进程退出时才还原，两轮同时跑会互相改写对方正在加载的模块，所以构建与测试一律串行。
发现测试输出目录里残留着上一轮异常退出留下的插桩模块时拒绝运行该套件（重新构建即可复原）。

任一套件失败以非零状态退出，但两个套件都会跑完。每个套件运行前先撤掉它上一轮的 TRX、输出与 Cobertura；
运行后没有产出新的 TRX（开了 --coverage 时还要求同一次采集的非空 Cobertura 和 JSON 各一份）同样判失败，不会捡起上一轮或
别的运行的产物。
挂起保险：测试宿主连续 10 分钟没有任何用例开始或结束时（并发用例会推迟这个判定），VSTest 终止测试宿主，
该套件按失败退出。中止的这一轮 TRX 可能缺失或只含部分结果；Cobertura 即使存在也不能作为覆盖率结果；
<套件>.txt 里记有中止时正在运行的用例（The test running when the crash occurred），归位的用例序列附件
<套件>.Sequence_*.xml 能把挂起的理论用例定位到具体实参。不收集转储。全量套件里最慢的用例（带覆盖率运行的
全屏大图解码）实测约 83 秒，离这个上限很远。
退出码：0 全部通过；1 有套件失败、挂起或缺产物；2 参数错误（缺值、空值、以 - 开头的取值），或设置了
UPDATE_SNAPSHOTS（本项目不使用外部快照基线）。
EOF
}

usage_argument() {
    printf 'build/test.sh：%s\n' "$1" >&2
    exit 2
}

orig_args=("$@")
coverage=0
no_build=0
filter=""
fast_classes=()
results=""
results_given=0
coverage_dir=""
coverage_dir_given=0
while (($#)); do
    case "$1" in
        --coverage) coverage=1 ;;
        --coverage-dir)
            (($# >= 2)) || usage_argument "--coverage-dir 缺少目录"
            [[ -n "$2" && "$2" != -* ]] || usage_argument "--coverage-dir 的目录不能为空，也不能以 - 开头（得到「$2」）"
            coverage_dir=$2
            coverage_dir_given=1
            shift
            ;;
        --coverage-dir=*)
            value=${1#--coverage-dir=}
            [[ -n "$value" && "$value" != -* ]] || usage_argument "--coverage-dir 的目录不能为空，也不能以 - 开头（得到「$value」）"
            coverage_dir=$value
            coverage_dir_given=1
            ;;
        --no-build) no_build=1 ;;
        --fast-shards)
            (($# > 1 && no_build && !coverage && results_given)) && [[ -z "$filter" ]] ||
                usage_argument "--fast-shards 仅用于 --no-build 结果目录后的快检类清单"
            shift
            for name in "$@"; do
                [[ "$name" =~ ^Lv6\.Remark\.Tests\.[A-Za-z0-9_.]+$ ]] ||
                    usage_argument "--fast-shards 需要测试类全名"
            done
            fast_classes=("$@")
            break
            ;;
        --filter)
            (($# >= 2)) || usage_argument "--filter 缺少表达式"
            [[ -n "$2" && "$2" != -* ]] || usage_argument "--filter 的表达式不能为空，也不能以 - 开头（得到「$2」）"
            filter=$2
            shift
            ;;
        --filter=*)
            value=${1#--filter=}
            [[ -n "$value" && "$value" != -* ]] || usage_argument "--filter 的表达式不能为空，也不能以 - 开头（得到「$value」）"
            filter=$value
            ;;
        -h | --help)
            usage
            exit 0
            ;;
        -*)
            printf 'build/test.sh：未知参数 %s\n\n' "$1" >&2
            usage >&2
            exit 2
            ;;
        *)
            (( ! results_given)) || usage_argument "只能指定一个结果目录"
            [[ -n "$1" ]] || usage_argument "结果目录不能为空"
            results=$1
            results_given=1
            ;;
    esac
    shift
done
results=${results:-$root/artifacts/test}
if (( ! coverage_dir_given)); then
    coverage_dir=$root/artifacts/coverage
fi

# 独立 build/test.sh 绝不允许写进门禁专用证据目录 artifacts/check/，避免覆盖全量或快检的权威产物；
# build/check.sh 运行期传进来的是 artifacts/.check-work.xxxxxxxx/bundle，不落在这个目录下。
if ! python3 - "$root" "$results" "$coverage_dir" <<'PY'
import os, sys
root, results_dir, cov_dir = sys.argv[1:]
check_dir = os.path.realpath(os.path.join(root, "artifacts", "check"))
for path in (results_dir, cov_dir):
    resolved = os.path.realpath(path)
    if resolved == check_dir or resolved.startswith(check_dir + os.sep):
        sys.exit(1)
PY
then
    usage_argument "禁止把结果目录或覆盖率目录指向门禁专用目录 artifacts/check/"
fi

# 单一工作区锁：还原、构建与测试都在锁内进行。统一门禁已经持锁时（它是本进程的祖先）直接放行；
# 否则在这里排队等另一轮门禁或测试结束，拿到锁后以同样的参数重新执行自己。锁由 python 持有并以
# O_CLOEXEC 打开，bash、dotnet、testhost 都不会继承锁的文件描述符，监管进程被杀时锁随它一起释放。
report="$root/build/check-report.py"
lockfile="$root/artifacts/.workspace.lock"
if ! python3 "$report" lock-held "$lockfile"; then
    exec python3 "$report" lock --wait --owner test "$lockfile" -- bash "$root/build/test.sh" ${orig_args[@]+"${orig_args[@]}"}
fi

mkdir -p -- "$results"
results=$(cd -- "$results" && pwd)
if ((coverage)); then
    mkdir -p -- "$coverage_dir"
    coverage_dir=$(cd -- "$coverage_dir" && pwd)
fi

# 上次被中断的运行（进程已不在）留下的私有结果目录顺手清掉；仍在运行的进程的目录不动。
discard_abandoned_private_dirs() {
    local dir base pid
    for dir in "$results"/.vstest-*.????????; do
        [[ -d "$dir" ]] || continue
        base=${dir##*/}
        base=${base%.*}
        pid=${base##*.}
        if [[ ! "$pid" =~ ^[0-9]+$ ]]; then
            continue
        fi
        if ! kill -0 "$pid" 2>/dev/null && [[ ! -d "/proc/$pid" ]]; then
            rm -rf -- "$dir"
        fi
    done
}

# 运行前撤掉这个套件上一轮的产物：结果目录里的旧 TRX、旧输出，以及覆盖率目录里它的旧 Cobertura。
# 这样本次没有产出新文件时，后面核对的是「确实没有」，而不是上一轮留下的结果。
discard_previous_outputs() {
    local suite=$1
    rm -f -- "$results/$suite.trx" "$results/$suite.txt" "$results/$suite".Sequence_*.xml
    if ((coverage)); then
        rm -f -- "$coverage_dir/$suite.cobertura.xml" "$coverage_dir/$suite.json"
    fi
}

# 两种报告必须来自同一采集目录，JSON 保留同一行各分支身份供离线对照。
collect_coverage() {
    local suite=$1 private=$2
    local -a xml=("$private"/*/coverage.cobertura.xml) json=("$private"/*/coverage.json)
    if ((${#xml[@]} != 1 || ${#json[@]} != 1)) ||
        [[ ! -s "${xml[0]}" || ! -s "${json[0]}" || "${xml[0]%/*}" != "${json[0]%/*}" ]]; then
        echo "[test] $suite 应在同一目录产出唯一非空的 coverage.cobertura.xml 和 coverage.json" >&2
        status=1
        return
    fi
    if ! python3 -m json.tool "${json[0]}" >/dev/null; then
        echo "[test] $suite 产出的 coverage.json 无法解析" >&2
        status=1
        return
    fi
    mv -- "${xml[0]}" "$coverage_dir/$suite.cobertura.xml"
    mv -- "${json[0]}" "$coverage_dir/$suite.json"
    echo "[test] 覆盖率：$coverage_dir/$suite.cobertura.xml、$coverage_dir/$suite.json"
}

# 只删本次 mktemp 建在结果目录下的私有子目录，变量异常时宁可不删。
remove_private_dir() {
    local dir=$1
    if [[ "${dir#"$results/.vstest-"}" != "$dir" ]]; then
        rm -rf -- "$dir"
    fi
}

discard_abandoned_private_dirs

if ((no_build)); then
    echo "[test] --no-build：直接运行现有 Release x64 产物"
else
    # 写入前先移除同名文件（或可能指向其他目录的符号链接），防止通过符号链接覆盖门禁证据。
    rm -f -- "$results/dotnet-info.txt" "$results/restore.txt" "$results/build.txt"
    dotnet --info > "$results/dotnet-info.txt"
    dotnet restore lv6-remark.sln -p:Platform=x64 2>&1 | tee "$results/restore.txt"
    dotnet build lv6-remark.sln -c Release -p:Platform=x64 --no-restore 2>&1 | tee "$results/build.txt"
fi
# runsettings 只要声明了 DataCollectionRunSettings 就会采集，所以覆盖率配置单独放在 coverage.runsettings。
settings=build/test.runsettings
if ((coverage)); then
    settings=build/coverage.runsettings
fi

status=0
for suite in Lv6.Remark.Tiff.Tests Lv6.Remark.Tests; do
    discard_previous_outputs "$suite"
    # 上一轮带 --coverage 的会话异常退出（测试宿主崩溃）时 Coverlet 来不及还原，测试输出目录里会留着
    # 插桩后的模块。带着它们跑出来的结果不可信，发现即拒绝；重新构建会重新拷贝原件。检测按 CLI 元数据
    # 进行（check-report.py clean-modules），不看文件名也不靠字节串匹配。
    if ! python3 "$report" clean-modules "tests/$suite"/bin/x64/Release/net*; then
        echo "[test] $suite 的测试输出目录残留插桩模块，跳过运行" >&2
        status=1
        continue
    fi
    if [[ "$suite" == Lv6.Remark.Tests ]] && ((${#fast_classes[@]})); then
        python3 build/fast_shards.py "$results" "${fast_classes[@]}" 2>&1 | tee "$results/$suite.txt" || status=1
        continue
    fi
    # 该套件独享的 VSTest 结果目录：并发的其它运行写不进来，跑完取回本次的 TRX、Cobertura 与测试序列附件。
    private=$(mktemp -d "$results/.vstest-$suite.$$.XXXXXXXX")
    # 挂起保险：测试宿主连续 10 分钟没有任何用例开始或结束即判挂起——终止测试宿主、本轮按失败退出，
    # 输出里记下当时在跑的用例。
    # 没有这道保险，一个永不结束的用例会让整轮测试无限期等着它（2026-12-13 并发泳道实见）。
    # 不收集转储：默认的完整转储一份就有 1 GB，占满内存盘后门禁自己也会失败。
    args=(dotnet test "tests/$suite" -c Release -p:Platform=x64 --no-build
        --settings "$settings" --results-directory "$private"
        --logger "trx;LogFileName=$suite.trx"
        --blame-hang --blame-hang-timeout 10m --blame-hang-dump-type none)
    if ((coverage)); then
        args+=("--collect:XPlat Code Coverage")
    fi
    if [[ "$suite" == Lv6.Remark.Tests && -n "$filter" ]]; then
        args+=(--filter "$filter")
    fi
    suite_ok=1
    "${args[@]}" 2>&1 | tee "$results/$suite.txt" || { status=1; suite_ok=0; }
    if [[ -s "$private/$suite.trx" ]]; then
        mv -f -- "$private/$suite.trx" "$results/$suite.trx"
    else
        echo "[test] $suite 本轮没有产出 TRX（$results/$suite.trx）" >&2
        status=1
        suite_ok=0
    fi
    if ((coverage)); then
        # 中止或失败的运行也会留下 Cobertura，但那份数字只覆盖跑到一半的用例；
        # 归档它会让门禁的覆盖率摘要接受中止产物（回归实测）。
        if ((suite_ok)); then
            collect_coverage "$suite" "$private"
        else
            echo "[test] $suite 本轮未通过，跳过覆盖率归档（中止产物不作为覆盖率证据）" >&2
        fi
    fi
    # 挂起中止时 VSTest 留下用例序列附件（<私有目录>/<GUID>/Sequence_*.xml）：控制台里的限定名不带实参，
    # 只有它能把挂起的理论用例定位到具体实参。私有目录随后要删，先把附件归位到结果目录，路径记进套件日志。
    while IFS= read -r -d '' seq; do
        name=$suite.$(basename -- "$seq")
        mv -f -- "$seq" "$results/$name"
        echo "[test] $suite 本轮的用例序列附件（挂起中止时定位到具体实参）：$results/$name" | tee -a "$results/$suite.txt"
    done < <(find "$private" -mindepth 2 -maxdepth 2 -regextype posix-extended -type f -regex '.*/[[:xdigit:]]{8}-[[:xdigit:]]{4}-[[:xdigit:]]{4}-[[:xdigit:]]{4}-[[:xdigit:]]{12}/Sequence_[^/]*\.xml' -print0 | sort -z)
    remove_private_dir "$private"
done
exit "$status"
