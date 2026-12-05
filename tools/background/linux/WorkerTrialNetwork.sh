#!/usr/bin/env bash

worker_online_profile=20-worker-online.conf
worker_smtp_profile=30-worker-smtp.conf
worker_webhook_profile=40-worker-webhook.conf
worker_smtp_credential=/etc/credstore.encrypted/crs-worker-trial.smtp
worker_webhook_credential=/etc/credstore.encrypted/crs-worker-trial.webhook

worker_network_uses_smtp() { [[ $1 == online-smtp || $1 == online-smtp-webhook ]]; }
worker_network_uses_webhook() { [[ $1 == online-webhook || $1 == online-smtp-webhook ]]; }

worker_check_online_profile() {
    # 仅接受联网开关，发行包即使通过指纹检查也不能借此覆盖其他服务权限。
    cmp -s -- "$1" <(printf '[Service]\nPrivateNetwork=no\n') || fail '发行包或已安装的联网配置与受管配置不符。'
}

worker_check_smtp_profile() {
    cmp -s -- "$1" <(printf '[Service]\nLoadCredentialEncrypted=crs-worker-trial.smtp:%s\n' "$worker_smtp_credential") ||
        fail 'SMTP 覆盖与受管配置不符。'
}

worker_check_webhook_profile() {
    cmp -s -- "$1" <(printf '[Service]\nLoadCredentialEncrypted=crs-worker-trial.webhook:%s\n' "$worker_webhook_credential") ||
        fail 'Webhook 覆盖与受管配置不符。'
}

worker_check_notification_credential() {
    local path=$1 directory=${1%/*} mode
    [[ -d $directory && ! -L $directory && -f $path && ! -L $path &&
        $(stat -c '%u:%g:%a:%h' -- "$path") == 0:0:600:1 ]] || fail "缺少受保护的本机通知凭据：${path##*/}"
    mode=$(stat -c '%u:%g:%a' -- "$directory")
    [[ $mode == 0:0:700 || $mode == 0:0:755 ]] || fail '通知凭据目录权限不符。'
}

worker_verify_notification_credential() {
    local path=$1 kind=$2 release=$3 dotnet_path=$4
    worker_check_notification_credential "$path"
    /usr/bin/systemd-creds decrypt --name="${path##*/}" "$path" - |
        "$dotnet_path" "$release/CRS.Worker.Service.Linux.dll" "--check-$kind-configuration" || fail '目标通知凭据未通过验证。'
}

worker_print_network_configuration() {
    local worker_mode=$1 network=$2
    printf 'CRS_WORKER_MODE=%s\n' "$worker_mode"
    if [[ $network != isolated ]]; then printf 'CRS_WORKER_NETWORK=online\n'; fi
    if worker_network_uses_smtp "$network"; then printf 'CRS_WORKER_SMTP=systemd\n'; fi
    if worker_network_uses_webhook "$network"; then printf 'CRS_WORKER_WEBHOOK=systemd\n'; fi
}

worker_check_managed_override() {
    [[ -f $1 && ! -L $1 && $(stat -c '%u:%g:%a:%h' -- "$1") == 0:0:644:1 ]] || fail '受管覆盖文件权限不符。'
}

worker_read_network_mode() {
    local config=$1/worker-mode.env unit_path=$2
    if [[ ! -e $config && ! -L $config ]]; then
        if grep -Fxq "EnvironmentFile=$config" "$unit_path"; then fail '缺少首装登记的 Worker 模式文件。'; fi
        printf 'isolated\n'
        return
    fi
    [[ -f $config && ! -L $config && $(stat -c '%u:%g:%a:%h' -- "$config") == 0:0:600:1 ]] || fail 'Worker 模式文件权限不符。'
    case $(< "$config") in
        'CRS_WORKER_MODE=--offline-business'|'CRS_WORKER_MODE=--scheduled-business') printf 'isolated\n' ;;
        $'CRS_WORKER_MODE=--scheduled-business\nCRS_WORKER_NETWORK=online') printf 'online\n' ;;
        $'CRS_WORKER_MODE=--scheduled-business\nCRS_WORKER_NETWORK=online\nCRS_WORKER_SMTP=systemd') printf 'online-smtp\n' ;;
        $'CRS_WORKER_MODE=--scheduled-business\nCRS_WORKER_NETWORK=online\nCRS_WORKER_WEBHOOK=systemd') printf 'online-webhook\n' ;;
        $'CRS_WORKER_MODE=--scheduled-business\nCRS_WORKER_NETWORK=online\nCRS_WORKER_SMTP=systemd\nCRS_WORKER_WEBHOOK=systemd') printf 'online-smtp-webhook\n' ;;
        *) fail 'Worker 模式文件内容无效。' ;;
    esac
}

worker_check_loaded_network() {
    local unit=$1 unit_path=$2 network=$3 verify_credential=${4:-true} drop_ins private_network expected
    local override=$unit_path.d/$worker_online_profile
    local smtp=$unit_path.d/$worker_smtp_profile
    local webhook=$unit_path.d/$worker_webhook_profile
    drop_ins=$(systemctl show -p DropInPaths --value "$unit") || fail '无法读取 systemd 服务覆盖列表。'
    private_network=$(systemctl show -p PrivateNetwork --value "$unit") || fail '无法读取 systemd 网络配置。'
    if [[ $network != isolated ]]; then
        expected=$override
        if worker_network_uses_smtp "$network"; then expected+=" $smtp"; fi
        if worker_network_uses_webhook "$network"; then expected+=" $webhook"; fi
        [[ $drop_ins == "$expected" && $private_network == no &&
            -d $unit_path.d && ! -L $unit_path.d && $(stat -c '%u:%g:%a' -- "$unit_path.d") == 0:0:755 ]] ||
            fail 'systemd 联网覆盖与首装登记不符。'
        worker_check_managed_override "$override"
        worker_check_online_profile "$override"
        if worker_network_uses_smtp "$network"; then
            worker_check_managed_override "$smtp"
            worker_check_smtp_profile "$smtp"
            if $verify_credential; then worker_check_notification_credential "$worker_smtp_credential"; fi
        elif [[ -e $smtp || -L $smtp ]]; then fail '存在未经首装登记的 SMTP 覆盖。'; fi
        if worker_network_uses_webhook "$network"; then
            worker_check_managed_override "$webhook"
            worker_check_webhook_profile "$webhook"
            if $verify_credential; then worker_check_notification_credential "$worker_webhook_credential"; fi
        elif [[ -e $webhook || -L $webhook ]]; then fail '存在未经登记的 Webhook 覆盖。'; fi
    else
        [[ -z $drop_ins && $private_network == yes && ! -e $override && ! -L $override &&
            ! -e $smtp && ! -L $smtp && ! -e $webhook && ! -L $webhook ]] ||
            fail 'systemd 网络隔离或服务覆盖与首装登记不符。'
    fi
}
