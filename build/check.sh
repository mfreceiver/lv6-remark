#!/usr/bin/env bash
# 统一门禁：构建、静态检查、测试、发布预演一次跑完，任一步失败即非零退出。
#   bash build/check.sh                    合入前全量：干净 Release x64 审计构建、静态检查、全部测试并采集覆盖率
#   bash build/check.sh --fast             日常快检：Release x64 审计构建（--no-incremental）、静态检查、快检集测试，不采集覆盖率，不替代全量
#   bash build/check.sh --verify-package   另外实际出包并核对发布 ZIP，可与以上两种模式组合
#   两种模式都在界面中文化扫描之后、静态检查之前做空白格式校验（tools/check_format.py）。
set -Eeuo pipefail

# 快照取帧断言只验证确定性，不依赖外部 PNG 基线；仍拒绝 UPDATE_SNAPSHOTS，避免旧工作流误触。
if [[ -n "${UPDATE_SNAPSHOTS:-}" ]]; then
    printf '[check] 拒绝运行：检测到 UPDATE_SNAPSHOTS="%s"（本项目不使用外部快照基线）。\n' "$UPDATE_SNAPSHOTS" >&2
    exit 2
fi
unset UPDATE_SNAPSHOTS

# 测试临时目录固定落在 /tmp，不继承调用方的 TMPDIR，保证测试环境一致。
export TMPDIR=/tmp
# 构建摘要固定为英文，下面对 0 Warning(s) 的核对才不受终端语言影响。
export DOTNET_CLI_UI_LANGUAGE=en

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
cd "$root"

# --fast 快检集：Lv6.Remark.Tiff.Tests 全量，加上 Lv6.Remark.Tests 的下列测试类（登记在 SMOKE_TESTS.md §1）。
# 改动清单时同步文档；门禁会核对实际选中的测试类与清单完全一致。
fast_classes=(
    Lv6.Remark.Tests.Persistence.CaptureTests
    Lv6.Remark.Tests.Persistence.DocumentSwitchTests
    Lv6.Remark.Tests.Persistence.ImageImportTests
    Lv6.Remark.Tests.Persistence.PixelBridgeVectorTests
    Lv6.Remark.Tests.Persistence.MtifExportServiceTests
    Lv6.Remark.Tests.Persistence.MtifImportServiceTests
    Lv6.Remark.Tests.Persistence.MtifSerializerTests
    Lv6.Remark.Tests.Persistence.SaveCaptureRegressionTests
    Lv6.Remark.Tests.Persistence.SaveTransactionTests
    Lv6.Remark.Tests.Persistence.TraceSerializerTests
    Lv6.Remark.Tests.BatchConversion.BatchConversionDialogTests
    Lv6.Remark.Tests.BatchConversion.BatchConversionTests
    Lv6.Remark.Tests.Editor.AnnotationGeometryScalerTests
    Lv6.Remark.Tests.Editor.EditorCoreMtifImportTests
    Lv6.Remark.Tests.Editor.EditorCoreTests
    Lv6.Remark.Tests.Editor.ProjectRecoveryTests
    Lv6.Remark.Tests.Infrastructure.CaptureFixtureTests
    Lv6.Remark.Tests.Infrastructure.SettingsStoreTests
    Lv6.Remark.Tests.Infrastructure.FileAssociationTests
    Lv6.Remark.Tests.Infrastructure.ThemeTokensTests
    Lv6.Remark.Tests.Browser.BrowserTransferTests
    Lv6.Remark.Tests.Browser.BrowserTransferInputTests
    Lv6.Remark.Tests.Browser.BrowserExportTests
    Lv6.Remark.Tests.Browser.BrowserFullscreenTests
    Lv6.Remark.Tests.Browser.BrowserGroupedNavigationTests
    Lv6.Remark.Tests.Browser.BrowserSettingsTests
    Lv6.Remark.Tests.Browser.BrowserSortOrderTests
    Lv6.Remark.Tests.Browser.DirectoryTreeGestureTests
    Lv6.Remark.Tests.Browser.DirectoryTreeRowTests
    Lv6.Remark.Tests.Browser.DirectoryTreeScaleTests
    Lv6.Remark.Tests.Browser.FileEditorDiagnosticsTests
    Lv6.Remark.Tests.Browser.FileOutcomeToastsTests
    Lv6.Remark.Tests.Browser.FileRecyclerLayoutTests
    Lv6.Remark.Tests.Browser.ImageSessionTests
    Lv6.Remark.Tests.Browser.MiddleEllipsisTextTests
    Lv6.Remark.Tests.Browser.NativeFileIconPixelTests
    Lv6.Remark.Tests.Integration.InstanceBrokerTests
    Lv6.Remark.Tests.Snapshots.SnapshotCaptureDeterminismTests
)

usage() {
    cat <<'EOF'
用法：build/check.sh [--fast] [--verify-package]

  （无参数）           合入前全量门禁：Release x64 审计构建（警告即错误、--no-incremental 并挂
                        Audit.targets + Lv6AuditAnalyzer）、界面中文化扫描、空白格式校验（tools/check_format.py，
                        只校验受检源码，解决方案全部工程按 Release x64 装载）、架构边界检查（复用第 2 步
                        回执与 SARIF）、独立 Recommended 诊断基线检查、两个测试工程全量并采集 XPlat Code Coverage、发布预演。
  --fast               日常快检：同样的 Release x64 审计构建、界面中文化扫描、空白格式校验与架构边界
                        检查、快检集测试（Lv6.Remark.Tiff.Tests
                        全量加 SMOKE_TESTS.md 登记的 Lv6.Remark.Tests 测试类，不采集覆盖率）、发布预演。默认跳过 Recommended 诊断阶段。
                        快检不替代全量，合入前仍须运行不带 --fast 的全量门禁（D117）。
  --verify-package     另外执行真实出包（输出到本轮暂存区，不写 dist/），核对发布 ZIP
                        不含 coverlet、xunit、testhost、Avalonia.Headless、名称带 .tests. 的任何文件
                        （测试程序集及其 deps.json、runtimeconfig.json 等附属文件）、经过 Coverlet
                        插桩的程序集，以及只供静态门禁使用的工具资产（Microsoft.CodeAnalysis*、
                        Lv6.Remark.StaticAudit*、Microsoft.Build*）。
  -h, --help           显示本说明。

LV6_CHECK_RECOMMENDED=1 可为快检增加诊断阶段；不设置时全量运行、快检跳过。
任一步失败即以非零状态退出（静态检查透传自身退出码：1 违规/漂移、2 基础设施错误；空白格式校验：
                        1 有文件不符合 .editorconfig 的空白或文件格式规则，2 校验没能完成或无法确认
                        覆盖范围）；未知参数或开关值无效退出码 2。

快检应用测试默认三进程独立副本，LV6_FAST_SHARDS=1 切回串行。全量保持串行。

证据目录（门禁独占，build/test.sh 不写这里）：
  artifacts/check/full/   全量：dotnet-info.txt、build.txt、audit-tool-build.txt、audit/（本轮回执与
                          SARIF v2.1）、diagnostic-audit/、check_diagnostics.txt、check_ui_language.txt、
                          dotnet-format.txt、check_boundaries.txt、publish-dry-run.txt、
                          <套件>.txt 与 <套件>.trx；覆盖率在 coverage/<套件>.cobertura.xml、coverage/<套件>.json 与
                          coverage/summary.md，数字只来自这次通过的全量运行。
  artifacts/check/fast/   快检：默认不含 diagnostic-audit/、check_diagnostics.txt 和 coverage/。
  两种模式都附 stages.tsv、timings.md 和 timings.json，按模式记录阶段与测试耗时。
运行期间只读写本轮独享的暂存区 artifacts/.check-work.xxxxxxxx（bundle/ 对应最终目录结构），
全部校验通过后由 build/check-report.py publish 原子替换发布：旧目录先挪开、新目录改名到位，失败则
回滚旧证据。未通过时不发布：上一轮的证据原样保留，本轮的暂存区保留下来并在结尾打印路径。

工作区锁：整个门禁（含构建与测试）在 artifacts/.workspace.lock 的排他锁下运行。同一工作区里另一轮
build/check.sh 或 build/test.sh 正在运行时，本轮立即退出 1，不排队；门禁运行期间外部启动的
build/test.sh 会在还原与构建之前排队等待，替换不了门禁的证据，也不会改写它正在使用的测试输出目录。

环境约定：
  UPDATE_SNAPSHOTS     只要设置了非空值就拒绝运行（退出码 2）：本项目不使用外部快照基线。
  TMPDIR               固定为 /tmp，不继承调用方的值，保证测试结果一致。
EOF
}

orig_args=("$@")
fast=0
verify_package=0
while (($#)); do
    case "$1" in
        --fast) fast=1 ;;
        --verify-package) verify_package=1 ;;
        -h | --help)
            usage
            exit 0
            ;;
        *)
            printf 'build/check.sh：未知参数 %s\n\n' "$1" >&2
            usage >&2
            exit 2
            ;;
    esac
    shift
done

if [[ ${LV6_FAST_SHARDS:-3} != 3 && ${LV6_FAST_SHARDS:-3} != 1 ]]; then
    echo 'build/check.sh：LV6_FAST_SHARDS 只接受 1、3 或未设置。' >&2
    exit 2
fi

# 一个开关控制快检是否附加 Recommended 阶段，全量始终执行。
if [[ -n "${LV6_CHECK_RECOMMENDED:-}" && "$LV6_CHECK_RECOMMENDED" != 1 ]]; then
    printf 'build/check.sh：LV6_CHECK_RECOMMENDED 只接受 1 或未设置。\n' >&2
    exit 2
fi
recommended=1
if ((fast)) && [[ "${LV6_CHECK_RECOMMENDED:-}" != 1 ]]; then
    recommended=0
fi

# 单一工作区锁：门禁本身不持锁时（不是由另一轮持锁的进程启动），先试着非阻塞拿锁，拿不到立即退出；
# 拿到后以同样的参数重新执行自己，锁由 python 监管进程持有并以 O_CLOEXEC 打开，bash、dotnet、
# MSBuild、testhost、tee 都不会继承锁的文件描述符，监管进程被杀时锁随它一起释放。
report="$root/build/check-report.py"
lockfile="$root/artifacts/.workspace.lock"
mkdir -p -- "$root/artifacts"
if ! python3 "$report" lock-held "$lockfile"; then
    exec python3 "$report" lock --nonblock --owner check "$lockfile" -- bash "$root/build/check.sh" ${orig_args[@]+"${orig_args[@]}"}
fi

if ((fast)); then
    mode=快检
    published="$root/artifacts/check/fast"
else
    mode=全量
    published="$root/artifacts/check/full"
fi
# 本轮独享的暂存区：门禁运行期间的读写都在 bundle/ 里（结构与最终发布的目录一致），出包核对放在
# verify-package/；全部校验通过后 bundle/ 原子替换到发布目录，暂存区随之删除。
work=$(mktemp -d "$root/artifacts/.check-work.XXXXXXXX")
bundle="$work/bundle"
results="$bundle"
coverage_dir="$bundle/coverage"
verify_dir="$work/verify-package"
mkdir -p -- "$results"
if ((!fast)); then
    mkdir -p -- "$coverage_dir"
fi
# 门禁启动的时间标记：之后核对的 TRX 与 Cobertura 必须比它新，早于门禁启动的产物一律不算数。
run_marker="$work/.gate-start"
date -u +%Y-%m-%dT%H:%M:%SZ > "$run_marker"

current=参数解析
trap 'trap - ERR; printf "\n[check] ✘ 「%s」失败（%s模式，已用时 %ss）\n" "$current" "$mode" "$SECONDS" >&2' ERR
finish() {
    local status=$?
    if ((status == 0)); then
        if ! rm -rf -- "$work" 2>/dev/null; then
            printf '[check] 警告：新证据已发布到 %s，但清理暂存区 %s 失败（可手动删除）\n' "${published#"$root"/}" "${work#"$root"/}" >&2
        fi
    else
        rm -rf -- "$verify_dir" 2>/dev/null || true
        printf '[check] 本轮证据保留在 %s（门禁未通过，未发布到 %s）\n' "${work#"$root"/}" "${published#"$root"/}" >&2
    fi
    return "$status"
}
trap finish EXIT

step() {
    local name=$1 started=$SECONDS
    shift
    current=$name
    printf '\n▶ %s\n' "$name"
    "$@"
    local elapsed=$((SECONDS - started))
    printf '✔ %s（%ss）\n' "$name" "$elapsed"
    # 最后一步已将 bundle 移到发布目录，只记录此前的阶段，不回写已发布证据。
    if [[ -d "$bundle" ]]; then
        printf '%s\t%d\n' "$name" "$elapsed" >> "$bundle/stages.tsv"
    fi
}

fast_filter() {
    local name filter=""
    for name in "${fast_classes[@]}"; do
        filter+="|FullyQualifiedName~$name"
    done
    printf '%s' "${filter#|}"
}

write_env_info() {
    dotnet --info > "$results/dotnet-info.txt"
}

build_solution() {
    # 架构边界门禁（D129）：第 2 步构建本身挂载 Audit.targets 与编译期分析器，
    # 两种模式一律 --no-incremental，使每个工程都产出本轮令牌的 .receipt.json 与 SARIF v2.1，
    # 供随后的 tools/check_boundaries.py --audit-dir 零额外构建直接复核。
    if [[ ! -f "tools/check_boundaries.py" ]]; then
        printf '[check] 缺少静态检查脚本 tools/check_boundaries.py：静态检查不允许跳过，请从版本库恢复该文件。\n' >&2
        return 1
    fi
    local status=0
    python3 tools/check_boundaries.py build --results-dir "$results" || status=$?
    if ((status != 0)); then
        printf '[check] ✘ 审计构建失败，退出码 %s（本轮证据目录 %s）\n' \
            "$status" "${results#"$root"/}" >&2
        return "$status"
    fi
}

scan_ui_language() {
    python3 tools/check_ui_language.py | tee "$results/check_ui_language.txt"
}

run_static_checks() {
    # 架构边界检查（D129）为必经步骤：脚本缺失即失败，直接消费第 2 步的回执与 SARIF，
    # 并将脚本退出码原样透传（1 违规/漂移，2 基础设施错误，其余异常退出码同样透传）。
    if [[ ! -f "tools/check_boundaries.py" ]]; then
        printf '[check] 缺少静态检查脚本 tools/check_boundaries.py：静态检查不允许跳过，请从版本库恢复该文件。\n' >&2
        return 1
    fi
    printf '  ▸ tools/check_boundaries.py\n'
    local status=0
    python3 tools/check_boundaries.py --audit-dir "$results/audit" 2>&1 | tee "$results/check_boundaries.txt" || status=$?
    if ((status != 0)); then
        printf '[check] ✘ 静态检查脚本 tools/check_boundaries.py 失败，退出码 %s（完整输出见本轮证据 %s/check_boundaries.txt）\n' \
            "$status" "${results#"$root"/}" >&2
        return "$status"
    fi
}

run_recommended_checks() {
    local status=0
    if [[ ! -f "tools/check_diagnostics.py" ]]; then
        printf '[check] 缺少静态检查脚本 tools/check_diagnostics.py，请从版本库恢复。\n' >&2
        return 1
    fi
    printf '  ▸ tools/check_diagnostics.py（独立 Recommended 审计）\n'
    python3 tools/check_diagnostics.py --results-dir "$results/diagnostic-audit" 2>&1 | tee "$results/check_diagnostics.txt" || status=$?
    if ((status != 0)); then
        printf '[check] ✘ 诊断基线检查失败，退出码 %s（本轮证据 %s/check_diagnostics.txt）\n' "$status" "${results#"$root"/}" >&2
        return "$status"
    fi
}

# 空白格式门禁：按 .editorconfig 与格式化器默认规则校验缩进、成员换行、文件末换行与编码声明
# （仓库没有启用行尾空白裁剪与空行规则，这两类不在校验范围内）。
# 只校验、不改写受检源码。两种模式都执行；以第 2 步 Release x64 审计构建回执为受检集合基准，
# 在临时副本内还原、校验并逐文件覆写探测确认无遗漏（判定与退出码见 tools/check_format.py）。
check_format() {
    python3 tools/check_format.py --repo "$root" --audit-dir "$results/audit" --evidence "$results/dotnet-format.txt"
}

run_tests() {
    if ((fast)); then
        if [[ ${LV6_FAST_SHARDS:-3} == 1 ]]; then
            bash build/test.sh --no-build --filter "$(fast_filter)" "$results"
        else
            bash build/test.sh --no-build "$results" --fast-shards "${fast_classes[@]}"
        fi
    else
        # 覆盖率写进本轮暂存区，不与别的运行的产物混在一起。
        bash build/test.sh --no-build --coverage --coverage-dir "$coverage_dir" "$results"
    fi
}

require_fresh() {
    local file
    for file in "$@"; do
        if [[ ! -s "$file" || "$file" -ot "$run_marker" ]]; then
            echo "[check] ${file#"$root"/} 不是本轮产物（文件缺失，或早于门禁启动）" >&2
            return 1
        fi
    done
}

check_test_counts() {
    require_fresh "$results/Lv6.Remark.Tiff.Tests.trx" "$results/Lv6.Remark.Tests.trx"
    python3 build/check-report.py counts "$results/Lv6.Remark.Tiff.Tests.trx" "$results/Lv6.Remark.Tests.trx"
}

check_fast_set() {
    python3 build/check-report.py classes "$results/Lv6.Remark.Tests.trx" "${fast_classes[@]}"
}

summarize_coverage() {
    require_fresh "$coverage_dir/Lv6.Remark.Tiff.Tests.cobertura.xml" "$coverage_dir/Lv6.Remark.Tests.cobertura.xml"
    require_fresh "$coverage_dir/Lv6.Remark.Tiff.Tests.json" "$coverage_dir/Lv6.Remark.Tests.json"
    python3 build/check-report.py coverage "$coverage_dir/Lv6.Remark.Tiff.Tests.cobertura.xml" \
        "$coverage_dir/Lv6.Remark.Tests.cobertura.xml" | tee "$coverage_dir/summary.md"
}

publish_dry_run() {
    bash build/publish.sh --dry-run 2>&1 | tee "$results/publish-dry-run.txt"
}

verify_no_dev_tooling() {
    # 发布包只装产品：静态门禁的工具工程与它引用的 Roslyn/MSBuild 包不得进入 ZIP（D129）。
    python3 - "$verify_dir" <<'PY'
import sys
import zipfile
from pathlib import Path

forbidden = ("Microsoft.CodeAnalysis", "Lv6.Remark.StaticAudit", "Microsoft.Build")
archives = sorted(Path(sys.argv[1]).glob("lv6-remark-*.zip"))
if not archives:
    sys.exit(f"[check] {sys.argv[1]} 内没有 lv6-remark-*.zip，无法核对静态门禁工具资产")
hits = sorted(
    f"{archive.name}!/{entry}"
    for archive in archives
    for entry in zipfile.ZipFile(archive).namelist()
    if Path(entry).name.startswith(forbidden)
)
if hits:
    sys.exit("[check] ✘ 发布 ZIP 混入了只供静态门禁使用的工具资产：\n  " + "\n  ".join(hits))
print(f"发布包核对通过：{len(archives)} 个 ZIP 不含静态门禁工具资产（Microsoft.CodeAnalysis*、Lv6.Remark.StaticAudit*、Microsoft.Build*）")
PY
}

verify_release_package() {
    # 出包到本轮暂存区（真实磁盘、不进 git），不碰 dist/；门禁结束时随暂存区一起清理。
    bash build/publish.sh --output "$verify_dir"
    python3 build/check-report.py package "$verify_dir"
    verify_no_dev_tooling
}

publish_evidence() {
    # 同一文件系统内原子替换：旧目录先挪到暂存区，新目录改名到位；中途失败回滚旧证据。
    python3 build/check-report.py publish "$bundle" "$published"
}

invocation="bash build/check.sh"
test_scope=全量并采集覆盖率
if ((fast)); then
    invocation+=" --fast"
    test_scope=快检集
fi
if ((verify_package)); then
    invocation+=" --verify-package"
fi
printf '[check] %s模式（%s），本轮暂存区 %s\n' "$mode" "$invocation" "${work#"$root"/}"

step "环境信息" write_env_info
step "Release x64 构建（警告即错误）" build_solution
step "界面中文化扫描" scan_ui_language
step "空白格式校验（dotnet format whitespace --verify-no-changes）" check_format
step "静态检查" run_static_checks
if ((recommended)); then
    step "Recommended 诊断基线" run_recommended_checks
else
    printf '  ▸ 本轮跳过 Recommended 诊断基线阶段\n'
fi
step "测试（$test_scope）" run_tests
step "测试计数核对" check_test_counts
if ((fast)); then
    step "快检集核对" check_fast_set
else
    step "覆盖率摘要" summarize_coverage
fi
step "发布预演" publish_dry_run
if ((verify_package)); then
    step "发布包核对" verify_release_package
fi

# 只在所有校验通过后汇总。历史和排行仅用于定位性能变化，不参与门禁判定。
if ! python3 build/test-timings.py "$bundle" "$published" "${published##*/}"; then
    printf '[check] 警告：测试耗时汇总失败，请查看本轮 TRX。\n' >&2
fi
step "发布证据" publish_evidence
printf '\n[check] ✔ %s门禁通过，共 %ss，证据已发布到 %s\n' "$mode" "$SECONDS" "${published#"$root"/}"
if ((fast)); then
    printf '[check] 快检不替代全量：合入前仍须运行 bash build/check.sh（D117）。\n'
fi
