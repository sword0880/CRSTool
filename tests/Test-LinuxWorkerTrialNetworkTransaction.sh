#!/usr/bin/env bash
set -euo pipefail
umask 077

fail() { printf '%s\n' "$1" >&2; exit 1; }
usage() { fail '无效的网络切换参数。'; }
tools_dir=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")/../tools/background/linux" && pwd)
source "$tools_dir/WorkerTrialNetwork.sh"
source "$tools_dir/WorkerTrialNetworkTransaction.sh"
root=$(realpath -e -- "${TMPDIR:-/tmp}")
fixture=$(mktemp -d "$root/crs-network-txn.XXXXXXXX")
cleanup() {
    if [[ $fixture == "$root"/crs-network-txn.* && -d $fixture && ! -L $fixture &&
        $(realpath -e -- "$fixture") == "$fixture" ]]; then rm -rf -- "$fixture"; fi
}
trap cleanup EXIT

# 模拟 systemd 与文件归属，使用真实 Bash 文件写入、发布和记录重读。无须 root。
unit=crs-worker-trial.service
program=$fixture/program
config=$fixture/config
fixture_config=$config
state=$fixture/state
control=$fixture/control
unit_path=$fixture/$unit
journal=$control/transaction
network_journal=$control/network-transaction
block=$control/start-blocked
fixture_fingerprint=$(printf '%064d' 7)
mkdir -- "$program" "$config" "$state" "$control"
cp -- "$tools_dir/$unit" "$tools_dir/$worker_online_profile" "$tools_dir/$worker_smtp_profile" "$tools_dir/$worker_webhook_profile" "$program/"
cp -- "$program/$unit" "$unit_path"
printf 'CRS_WORKER_MODE=--scheduled-business\n' > "$config/worker-mode.env"
printf 'active\n' > "$fixture/active"
printf 'history-fixture\n' > "$state/results"
: > "$fixture/restarts"

if [[ $(uname -s) != Linux ]]; then
    # Windows 用替身覆盖 POSIX 权限和系统卷同步，真实 systemd 验收仍使用 Linux 原生命令。
    mkdir() { if [[ $1 == -m ]]; then shift 2; fi; command mkdir "$@"; }
    install() { if [[ $1 == -m ]]; then shift 2; fi; cp "$@"; }
    sync() { [[ $1 == -f ]]; }
fi

stat() {
    case ${*: -1} in
        "$fixture_config") printf '0:0:700\n' ;;
        "$network_journal"|"$fixture_config/worker-mode.env") printf '0:0:600:1\n' ;;
        "$unit_path.d") printf '0:0:755\n' ;;
        "$unit_path.d/"*) printf '0:0:644:1\n' ;;
        *) return 1 ;;
    esac
}

systemctl() {
    local profile path loaded=
    case $1 in
        show)
            case $3 in
                ActiveState) cat -- "$fixture/active" ;;
                PrivateNetwork) if [[ -e $unit_path.d/$worker_online_profile ]]; then printf 'no\n'; else printf 'yes\n'; fi ;;
                DropInPaths)
                    for profile in "$worker_online_profile" "$worker_smtp_profile" "$worker_webhook_profile"; do
                        path=$unit_path.d/$profile
                        if [[ -f $path ]]; then loaded+="${loaded:+ }$path"; fi
                    done
                    printf '%s\n' "$loaded"
                    ;;
                *) return 1 ;;
            esac
            ;;
        daemon-reload) test ! -e "$fixture/reload-failure" ;;
        reset-failed)
            # systemd 回收已停止的单元时，reset-failed 会报单元未加载。
            [[ $(< "$fixture/active") == failed ]] || return 1
            printf 'inactive\n' > "$fixture/active"
            ;;
        start)
            test ! -e "$block" || return 1
            printf 'active\n' > "$fixture/active"
            printf 'start\n' >> "$fixture/restarts"
            ;;
        *) return 1 ;;
    esac
}

verify_release() { [[ $1 == "$program" && $2 == "$fixture_fingerprint" ]] || fail '发行指纹不符。'; }
check_unit_base() { cmp -s -- "$unit_path" "$program/$unit" || fail '基础单元变化。'; }
check_release_unit() {
    check_unit_base
    local desired=${2:-$network}
    if [[ $desired != isolated ]]; then worker_check_online_profile "$1/$worker_online_profile"; fi
    if worker_network_uses_smtp "$desired"; then worker_check_smtp_profile "$1/$worker_smtp_profile"; fi
    if worker_network_uses_webhook "$desired"; then worker_check_webhook_profile "$1/$worker_webhook_profile"; fi
}
worker_check_notification_credential() { [[ -f $fixture/${1##*/} ]] || fail '缺少模拟凭据。'; }
worker_verify_notification_credential() { worker_check_notification_credential "$1"; }
dotnet=fixture-dotnet
check_unit() { worker_check_loaded_network "$unit" "$unit_path" "$network" "${1:-true}"; }
wait_health() { [[ $(< "$fixture/active") == active && ! -e $fixture/health-failure ]]; }
stop_guarded() { touch -- "$block"; printf 'inactive\n' > "$fixture/active"; }
lock_state() { exec {state_fd}< "$state/results"; }

reject() {
    local result
    set +e
    ( set -e; "$@" ) >"$fixture/rejection" 2>&1
    result=$?
    set -e
    ((result != 0)) || fail "应拒绝的切换请求被接受：$*"
}

reject prepare_network online "$(printf '%064d' 8)"
test ! -e "$network_journal"
prepare_network online "$fixture_fingerprint"
reject require_idle_network
test -f "$block"
test "$(< "$fixture/active")" = inactive
touch -- "$fixture/reload-failure"
reject finish_network activate
test -f "$block"
test "$(head -n 1 "$network_journal")" = Applying
if [[ $(worker_read_network_mode "$config" "$unit_path") != online ]]; then
    cat -- "$fixture/rejection" >&2
    fail '模拟重载故障之前未发布网络模式。'
fi
rm -- "$fixture/reload-failure"
touch -- "$unit_path.d/99-unmanaged.conf"
reject finish_network activate
grep -Fq '未经登记的服务覆盖' "$fixture/rejection"
test -f "$block"
rm -- "$unit_path.d/99-unmanaged.conf"
finish_network activate
test ! -e "$block"
test "$(head -n 1 "$network_journal")" = Committed
test "$(< "$fixture/active")" = active

# 模拟已起服但尚未落下提交记录，续跑只重新查健康，不多起一次。
write_network_phase Starting
finish_network activate
test "$(wc -l < "$fixture/restarts")" -eq 1

prepare_network isolated "$fixture_fingerprint"
touch -- "$fixture/health-failure"
reject finish_network activate
test -f "$block"
test "$(head -n 1 "$network_journal")" = Starting
rm -- "$fixture/health-failure"
finish_network restore
test ! -e "$block"
test "$(worker_read_network_mode "$config" "$unit_path")" = online
test "$(head -n 1 "$network_journal")" = Restored
test "$(< "$state/results")" = history-fixture

printf 'inactive\n' > "$fixture/active"
prepare_network isolated "$fixture_fingerprint"
finish_network activate
test "$(worker_read_network_mode "$config" "$unit_path")" = isolated
test "$(< "$fixture/active")" = inactive
test "$(wc -l < "$fixture/restarts")" -eq 3
test "$(< "$state/results")" = history-fixture

touch -- "$fixture/${worker_smtp_credential##*/}"
reject prepare_network online-smtp-webhook "$fixture_fingerprint"
test ! -e "$block"
test "$(worker_read_network_mode "$config" "$unit_path")" = isolated
touch -- "$fixture/${worker_webhook_credential##*/}"
prepare_network online-smtp-webhook "$fixture_fingerprint"
finish_network activate
test "$(worker_read_network_mode "$config" "$unit_path")" = online-smtp-webhook
prepare_network online-webhook "$fixture_fingerprint"
finish_network activate
test "$(worker_read_network_mode "$config" "$unit_path")" = online-webhook
test ! -e "$unit_path.d/$worker_smtp_profile"
test -f "$unit_path.d/$worker_webhook_profile"
test "$(< "$fixture/active")" = inactive
printf '网络事务通过：升级互斥、中断续跑、配置恢复、保持停止、资料保全和通知渠道独立切换。\n'
