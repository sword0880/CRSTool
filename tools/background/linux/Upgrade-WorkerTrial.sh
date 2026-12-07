#!/usr/bin/env bash
set -euo pipefail
umask 077

fail() { printf '%s\n' "$1" >&2; exit 1; }
usage() { fail '用法：Upgrade-WorkerTrial.sh (upgrade|prepare) <包目录> <候选指纹> <当前指纹>，activate|restore-previous|retry-candidate，(set-network|prepare-network) <isolated|online|online-smtp|online-webhook|online-smtp-webhook> <当前指纹>，或 activate-network|restore-network'; }

account=crs-worker-trial
unit=$account.service
program=/opt/$account
config=/etc/$account
state=/var/lib/$account
runtime=/run/$account
control=$state-maintenance
payload_root=/opt/.$account-upgrades
unit_path=/etc/systemd/system/$unit
journal=$control/transaction
network_journal=$control/network-transaction
block=$control/start-blocked
tools_dir=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
source "$tools_dir/WorkerTrialSnapshot.sh"
source "$tools_dir/WorkerTrialNetwork.sh"
source "$tools_dir/WorkerTrialNetworkTransaction.sh"
# 激活会移走当前发行目录。在切换前加载验包函数，后续可核对已移动的两个版本。
source "$tools_dir/Verify-WorkerTrialPackage.sh"

private_root() {
    [[ ! -L $1 ]] || fail "维护目录不可为链接：$1"
    if [[ ! -d $1 ]]; then mkdir -m 0700 -- "$1"; fi
    [[ $(stat -c '%u:%a' -- "$1") == 0:700 ]] || fail "维护目录权限不符：$1"
}

verify_release() { worker_verify_trial_package "$1" "$2"; }

check_unit_base() {
    [[ -f $unit_path && ! -L $unit_path ]] || fail '找不到首装登记的 systemd 单元。'
    grep -Fxq "ConditionPathExists=!$block" "$unit_path" || fail '当前单元缺少维护停启保护。'
    [[ $(systemctl show -p FragmentPath --value "$unit") == "$unit_path" ]] || fail '当前单元已被覆盖或尚未加载。'
}

check_unit() {
    check_unit_base
    [[ $(systemctl show -p NeedDaemonReload --value "$unit") == no ]] || fail '当前单元尚未重新加载。'
    worker_check_loaded_network "$unit" "$unit_path" "$network" "${1:-true}"
}

check_release_unit() {
    local desired=${2:-$network}
    cmp -s -- "$unit_path" "$1/$unit" || fail '本次升级需要沿用当前 systemd 单元。'
    if [[ $desired != isolated ]]; then worker_check_online_profile "$1/$worker_online_profile"; fi
    if worker_network_uses_smtp "$desired"; then worker_check_smtp_profile "$1/$worker_smtp_profile"; fi
    if worker_network_uses_webhook "$desired"; then worker_check_webhook_profile "$1/$worker_webhook_profile"; fi
}

select_transaction_paths() {
    old=$payload_root/$transaction_id/previous
    staged=$payload_root/$transaction_id/candidate
    backup=$control/$transaction_id
}

read_journal() {
    local -a values
    [[ -f $journal && ! -L $journal ]] || fail '没有可读取的升级记录。'
    mapfile -t values < "$journal"
    [[ ${#values[@]} == 4 && ${values[1]} =~ ^[0-9a-f]{64}$ && ${values[2]} =~ ^[0-9a-f]{64}$ &&
        ${values[1]} != "${values[2]}" && ${values[3]} =~ ^txn\.[A-Za-z0-9]{8}$ ]] || fail '升级记录格式无效。'
    phase=${values[0]}
    case $phase in Prepared|Ready|Switching|Starting|Restoring|Committed|Restored) ;; *) fail '升级记录阶段无效。' ;; esac
    previous=${values[1]}
    candidate=${values[2]}
    transaction_id=${values[3]}
    select_transaction_paths
}

write_phase() {
    local temp
    temp=$(mktemp "$control/.transaction.XXXXXXXX")
    printf '%s\n' "$1" "$previous" "$candidate" "$transaction_id" > "$temp"
    mv -T -- "$temp" "$journal"
    sync -f "$control"
    phase=$1
}

wait_health() {
    local pid reply deadline=$((SECONDS + 60))
    while ((SECONDS < deadline)); do
        pid=$(systemctl show -p MainPID --value "$unit") || return 1
        if [[ $pid =~ ^[1-9][0-9]*$ ]] &&
            reply=$(timeout 6s runuser -u "$account" -- env RUNTIME_DIRECTORY="$runtime" \
                "$dotnet" "$program/CRS.Worker.Service.Linux.dll" --health 2>/dev/null) &&
            jq -e --argjson pid "$pid" '.Code == "Ok" and .Health.State == "Running" and .Health.ProcessId == $pid and
                ([.Plugins[].PluginId] | sort) == ["crs.heartbeat", "crs.national-team", "crs.xueqiu-watch"] and
                all(.Plugins[]; .State == "Started")' <<< "$reply" >/dev/null; then return 0; fi
        case $(systemctl show -p ActiveState --value "$unit") in failed|inactive) return 1 ;; esac
        sleep 1
    done
    return 1
}

stop_guarded() {
    local active
    touch -- "$block"
    sync -f "$control"
    systemctl stop "$unit"
    active=$(systemctl show -p ActiveState --value "$unit")
    [[ ( $active == inactive || $active == failed ) &&
        $(systemctl show -p MainPID --value "$unit") == 0 ]] || fail '无法确认 Worker 已停止。'
}

lock_state() {
    local owner=$state/owner.lock
    [[ -d $state && ! -L $state && $(stat -c '%u:%a' -- "$state") == "$service_uid":700 &&
        -f $owner && ! -L $owner && $(stat -c '%u:%h' -- "$owner") == "$service_uid":1 ]] || fail '状态目录或停写租约不符。'
    exec {state_fd}< "$owner"
    flock -n "$state_fd" || fail 'Worker 状态仍由其他进程持有。'
}

start_active_release() {
    local fingerprint=$1 terminal=$2
    verify_release "$program" "$fingerprint"
    check_release_unit "$program"
    check_unit
    if [[ $(systemctl show -p ActiveState --value "$unit") == failed ]]; then systemctl reset-failed "$unit"; fi
    rm -f -- "$block"
    sync -f "$control"
    if systemctl start "$unit" && wait_health; then
        write_phase "$terminal"
        printf 'Worker 健康，已确认发行指纹 %s。\n' "$fingerprint"
    else
        stop_guarded
        fail "Worker 启动未通过健康检查，现场保留在 $phase。"
    fi
}

prepare() {
    local package=$1 target=$2 current=$3 platform transaction_root
    [[ $target =~ ^[0-9a-fA-F]{64}$ && $current =~ ^[0-9a-fA-F]{64}$ && ${target,,} != "${current,,}" ]] || usage
    [[ ! -e $block && ! -L $block ]] || fail '已有停启保护，请先恢复当前事务。'
    if [[ -e $journal || -L $journal ]]; then
        read_journal
        [[ $phase == Committed || $phase == Restored ]] || fail '已有未结束的 Worker 升级。'
    fi
    previous=${current,,}
    candidate=${target,,}
    verify_release "$program" "$previous"
    check_release_unit "$program"
    verify_release "$package" "$candidate"
    check_release_unit "$package"
    transaction_root=$(mktemp -d "$payload_root/txn.XXXXXXXX")
    transaction_id=${transaction_root##*/}
    select_transaction_paths
    mkdir -- "$staged"
    cp -RP --no-preserve=ownership,mode -- "$package/." "$staged/"
    verify_release "$staged" "$candidate"
    check_release_unit "$staged"
    platform=$(< "$staged/RELEASE_PLATFORM")
    [[ $platform == "$(< "$program/RELEASE_PLATFORM")" ]] || fail '候选包的目标架构与当前发行不同。'
    find -P "$staged" -type d -exec chmod 0755 {} +
    find -P "$staged" -type f -exec chmod 0644 {} +
    [[ $(systemctl show -p ActiveState --value "$unit") == active ]] && wait_health || fail '当前 Worker 未通过停服前健康检查。'
    sync -f "$payload_root"
    write_phase Prepared
    stop_guarded
    lock_state
    worker_snapshot_create "$state" "$backup" || fail '停写快照未通过完整性检查。'
    write_phase Ready
    exec {state_fd}<&-
    printf 'Worker 已停写并保全至 %s。\n' "$backup"
}

activate() {
    [[ $phase == Ready || $phase == Switching ]] || fail '当前阶段无法切换候选发行。'
    stop_guarded
    lock_state
    worker_snapshot_verify "$state" "$backup" || fail '现有资料与停写快照不符。'
    write_phase Switching
    if [[ ! -e $old && ! -L $old ]]; then
        verify_release "$program" "$previous"
        verify_release "$staged" "$candidate"
        mv -T -- "$program" "$old"
        sync -f "$payload_root"
    fi
    verify_release "$old" "$previous"
    if [[ ! -e $program && ! -L $program ]]; then
        verify_release "$staged" "$candidate"
        mv -T -- "$staged" "$program"
        sync -f "$payload_root"
    fi
    verify_release "$program" "$candidate"
    check_release_unit "$program"
    write_phase Starting
    exec {state_fd}<&-
    start_active_release "$candidate" Committed
}

restore_previous() {
    case $phase in Prepared|Ready|Switching|Restoring) ;; *) fail '候选可能已产生新资料，只能重试候选。' ;; esac
    stop_guarded
    lock_state
    if [[ $phase == Ready || $phase == Switching ]]; then
        worker_snapshot_verify "$state" "$backup" || fail '现有资料与停写快照不符。'
    fi
    if [[ -e $old || -L $old ]]; then
        verify_release "$old" "$previous"
        if [[ -e $program || -L $program ]]; then
            verify_release "$program" "$candidate"
            [[ ! -e $staged && ! -L $staged ]] || fail '暂存候选已存在，保留现场。'
            mv -T -- "$program" "$staged"
        fi
        mv -T -- "$old" "$program"
        sync -f "$payload_root"
    fi
    verify_release "$program" "$previous"
    check_release_unit "$program"
    write_phase Restoring
    exec {state_fd}<&-
    start_active_release "$previous" Restored
}

[[ $# -gt 0 ]] || usage
action=$1
case $action in
    upgrade|prepare) [[ $# == 4 ]] || usage ;;
    set-network|prepare-network) [[ $# == 3 ]] || usage ;;
    activate|restore-previous|retry-candidate|activate-network|restore-network) [[ $# == 1 ]] || usage ;;
    *) usage ;;
esac
[[ $EUID == 0 ]] || fail '请以本机 root 身份维护试运行服务。'
dotnet=$(command -v dotnet)
service_uid=$(id -u "$account")
[[ $service_uid != 0 ]] || fail '专用 Worker 账号不能是 root。'
private_root "$control"
[[ ! -L $control/operation.lock ]] || fail '维护租约路径不可为链接。'
exec {operation_fd}> "$control/operation.lock"
flock -n "$operation_fd" || fail '已有 Worker 升级或恢复在进行。'

case $action in
    set-network) prepare_network "$2" "$3"; if $network_change_needed; then finish_network activate; fi; exit 0 ;;
    prepare-network) prepare_network "$2" "$3"; exit 0 ;;
    activate-network) finish_network activate; exit 0 ;;
    restore-network) finish_network restore; exit 0 ;;
esac
require_idle_network
private_root "$payload_root"
network=$(worker_read_network_mode "$config" "$unit_path")
check_unit

case $action in
    upgrade) prepare "$2" "$3" "$4"; activate ;;
    prepare) prepare "$2" "$3" "$4" ;;
    activate) read_journal; activate ;;
    restore-previous) read_journal; restore_previous ;;
    retry-candidate)
        read_journal
        [[ $phase == Starting ]] || fail '当前阶段无需重试候选。'
        stop_guarded
        start_active_release "$candidate" Committed
        ;;
esac
