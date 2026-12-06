#!/usr/bin/env bash

# 由 Upgrade-WorkerTrial.sh 在取得原有维护租约后调用。此事务只写受管系统配置，不回滚业务资料。
valid_worker_network() {
    [[ $1 == isolated || $1 == online ]] || worker_network_uses_smtp "$1" || worker_network_uses_webhook "$1"
}

read_network_journal() {
    local -a values
    [[ -f $network_journal && ! -L $network_journal &&
        $(stat -c '%u:%g:%a:%h' -- "$network_journal") == 0:0:600:1 ]] || fail '没有可读取的网络切换记录。'
    mapfile -t values < "$network_journal"
    [[ ${#values[@]} == 5 && ${values[3]} =~ ^[0-9a-f]{64}$ && ${values[1]} != "${values[2]}" &&
        ( ${values[4]} == active || ${values[4]} == stopped ) ]] || fail '网络切换记录格式无效。'
    valid_worker_network "${values[1]}" && valid_worker_network "${values[2]}" || fail '网络切换记录模式无效。'
    network_phase=${values[0]}
    case $network_phase in Prepared|Applying|Starting|Restoring|Committed|Restored) ;; *) fail '网络切换记录阶段无效。' ;; esac
    network_previous=${values[1]}
    network_target=${values[2]}
    network_release=${values[3]}
    network_initial_state=${values[4]}
}

write_network_phase() {
    local temp
    temp=$(mktemp "$control/.network-transaction.XXXXXXXX")
    printf '%s\n' "$1" "$network_previous" "$network_target" "$network_release" "$network_initial_state" > "$temp"
    mv -T -- "$temp" "$network_journal"
    sync -f "$control"
    network_phase=$1
}

require_idle_network() {
    if [[ -e $network_journal || -L $network_journal ]]; then
        read_network_journal
        [[ $network_phase == Committed || $network_phase == Restored ]] || fail '已有未结束的网络切换，请先激活或恢复网络事务。'
    fi
}

check_scheduled_configuration() {
    [[ -d $config && ! -L $config && $(stat -c '%u:%g:%a' -- "$config") == 0:0:700 ]] || fail 'Worker 模式目录权限不符。'
    network=$(worker_read_network_mode "$config" "$unit_path")
    grep -Fxq -- 'CRS_WORKER_MODE=--scheduled-business' "$config/worker-mode.env" || fail '只有业务调度安装支持原位切换网络模式。'
}

check_target_network() {
    check_release_unit "$program" "$1"
    if worker_network_uses_smtp "$1"; then worker_verify_notification_credential "$worker_smtp_credential" smtp "$program" "$dotnet"; fi
    if worker_network_uses_webhook "$1"; then worker_verify_notification_credential "$worker_webhook_credential" webhook "$program" "$dotnet"; fi
}

prepare_network() {
    local target=$1 fingerprint=$2 active
    valid_worker_network "$target" && [[ $fingerprint =~ ^[0-9a-fA-F]{64}$ ]] || usage
    require_idle_network
    [[ ! -e $block && ! -L $block ]] || fail '已有停启保护，请先恢复当前事务。'
    if [[ -e $journal || -L $journal ]]; then
        read_journal
        [[ $phase == Committed || $phase == Restored ]] || fail '已有未结束的 Worker 升级。'
    fi
    verify_release "$program" "${fingerprint,,}"
    check_scheduled_configuration
    check_unit false
    check_transition_overrides
    check_release_unit "$program"
    check_target_network "$target"
    network_change_needed=false
    if [[ $network == "$target" ]]; then printf 'Worker 已登记网络模式 %s。\n' "$target"; return; fi

    active=$(systemctl show -p ActiveState --value "$unit")
    case $active in
        active) wait_health || fail '当前 Worker 未通过停服前健康检查。'; network_initial_state=active ;;
        inactive|failed) network_initial_state=stopped ;;
        *) fail 'Worker 状态正在变化，请核对后重试。' ;;
    esac
    network_previous=$network
    network_target=$target
    network_release=${fingerprint,,}
    write_network_phase Prepared
    stop_guarded
    network_change_needed=true
    printf 'Worker 已停写，待切换至 %s。\n' "$target"
}

check_transition_overrides() (
    local directory=$unit_path.d file
    if [[ ! -e $directory && ! -L $directory ]]; then return; fi
    [[ -d $directory && ! -L $directory && $(stat -c '%u:%g:%a' -- "$directory") == 0:0:755 ]] || fail '服务覆盖目录权限不符。'
    shopt -s dotglob nullglob
    for file in "$directory"/*; do
        worker_check_managed_override "$file"
        case ${file##*/} in
            "$worker_online_profile") worker_check_online_profile "$file" ;;
            "$worker_smtp_profile") worker_check_smtp_profile "$file" ;;
            "$worker_webhook_profile") worker_check_webhook_profile "$file" ;;
            *) fail '网络切换现场含未经登记的服务覆盖。' ;;
        esac
    done
)

install_network_override() {
    local temp
    temp=$(mktemp "${unit_path%/*}/.crs-worker-network.XXXXXXXX")
    install -m 0644 -- "$program/$1" "$temp"
    mv -T -- "$temp" "$unit_path.d/$1"
}

apply_network() {
    local desired=$1 temp
    check_transition_overrides
    if [[ $desired == isolated ]]; then
        if [[ -d $unit_path.d ]]; then
            rm -f -- "$unit_path.d/$worker_smtp_profile" "$unit_path.d/$worker_online_profile" "$unit_path.d/$worker_webhook_profile"
            rmdir -- "$unit_path.d"
        fi
    else
        if [[ ! -d $unit_path.d ]]; then mkdir -m 0755 -- "$unit_path.d"; fi
        install_network_override "$worker_online_profile"
        if worker_network_uses_smtp "$desired"; then install_network_override "$worker_smtp_profile"
        else rm -f -- "$unit_path.d/$worker_smtp_profile"; fi
        if worker_network_uses_webhook "$desired"; then install_network_override "$worker_webhook_profile"
        else rm -f -- "$unit_path.d/$worker_webhook_profile"; fi
        sync -f "$unit_path.d"
    fi
    temp=$(mktemp "$config/.worker-mode.XXXXXXXX")
    worker_print_network_configuration --scheduled-business "$desired" > "$temp"
    mv -T -- "$temp" "$config/worker-mode.env"
    sync -f "$config" "${unit_path%/*}"
    systemctl daemon-reload
    network=$(worker_read_network_mode "$config" "$unit_path")
    [[ $network == "$desired" ]] || fail '重读网络登记与目标模式不符。'
    check_unit
}

finish_network() {
    local direction=$1 desired terminal active locked=false
    read_network_journal
    [[ ! -L $block ]] || fail '停启保护路径不可为链接。'
    if [[ $direction == restore ]]; then
        if [[ $network_phase == Restored ]]; then return; fi
        [[ $network_phase != Committed ]] || fail '网络切换已提交，请重新发起切换。'
        desired=$network_previous
        terminal=Restored
    else
        if [[ $network_phase == Committed ]]; then return; fi
        [[ $network_phase != Restoring && $network_phase != Restored ]] || fail '网络事务正在恢复或已恢复。'
        desired=$network_target
        terminal=Committed
    fi
    verify_release "$program" "$network_release"
    check_unit_base
    check_scheduled_configuration
    [[ $network == "$network_previous" || $network == "$network_target" ]] || fail '现有网络模式与事务记录不符。'
    check_target_network "$desired"
    active=$(systemctl show -p ActiveState --value "$unit")
    if [[ ! -e $block && $network == "$desired" && $active == active && $network_initial_state == active &&
        ( $network_phase == Starting && $direction == activate || $network_phase == Restoring && $direction == restore ) ]]; then
        # 起服后进程退出但提交记录丢失时，核对原 PID 的健康状态，不重复重启。
        check_unit
        if wait_health; then write_network_phase "$terminal"; return; fi
    fi
    stop_guarded
    if [[ $network_initial_state == active || -e $state/owner.lock || -L $state/owner.lock ]]; then
        lock_state
        locked=true
    fi
    if [[ $direction == restore ]]; then write_network_phase Restoring; else write_network_phase Applying; fi
    apply_network "$desired"
    if $locked; then exec {state_fd}<&-; fi
    if [[ $direction == activate ]]; then write_network_phase Starting; fi
    # 停止并重载后，正常停止的单元可能已被 systemd 回收。只有实际处于 failed 才清除失败状态。
    if [[ $network_initial_state == active ]]; then
        active=$(systemctl show -p ActiveState --value "$unit")
        if [[ $active == failed ]]; then systemctl reset-failed "$unit"; fi
    fi
    rm -f -- "$block"
    sync -f "$control"
    if [[ $network_initial_state == active ]] && { ! systemctl start "$unit" || ! wait_health; }; then
        stop_guarded
        fail '网络模式切换未通过健康检查。可重试或恢复原配置，业务资料保留在原目录。'
    fi
    write_network_phase "$terminal"
    printf 'Worker 网络模式为 %s，发行指纹 %s。\n' "$desired" "$network_release"
}
