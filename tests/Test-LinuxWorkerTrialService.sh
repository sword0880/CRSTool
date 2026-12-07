#!/usr/bin/env bash
set -euo pipefail

package=$(realpath -- "${1:?需要已打包的 Linux Worker}")
expected=${2:?需要可信发行清单 SHA256}
trusted_tools=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")/../tools/background/linux" && pwd)
bash "$trusted_tools/Verify-WorkerTrialPackage.sh" "$package" "$expected"
tools_dir=$package/maintenance
dotnet=$(command -v dotnet)
account=crs-worker-trial
unit=$account.service
install=/opt/$account
runtime=/run/$account
state=/var/lib/$account
trial_override=/run/systemd/system/$unit.d
worker="$install/CRS.Worker.Service.Linux.dll"
install_options=()
scheduling_state=$state
private_network=yes
online_profile=20-worker-online.conf
online_override=/etc/systemd/system/$unit.d/$online_profile
smtp_override=/etc/systemd/system/$unit.d/30-worker-smtp.conf
webhook_override=/etc/systemd/system/$unit.d/40-worker-webhook.conf
expected_override=
case ${3:-} in
    '') ;;
    --scheduled) install_options=(--scheduled); scheduling_state=$state/scheduled-business ;;
    --online)
        install_options=(--scheduled --online)
        scheduling_state=$state/scheduled-business
        private_network=no
        expected_override=$online_override
        ;;
    --smtp)
        install_options=(--scheduled --online --smtp)
        scheduling_state=$state/scheduled-business
        private_network=no
        expected_override="$online_override $smtp_override"
        ;;
    --notifications)
        install_options=(--scheduled --online --smtp --webhook)
        scheduling_state=$state/scheduled-business
        private_network=no
        expected_override="$online_override $smtp_override $webhook_override"
        ;;
    *) printf '未知的试运行模式。\n' >&2; exit 2 ;;
esac

# 仅在隔离验证机使用实际的首装路径和临时测试覆盖。
sudo test ! -e "$trial_override"
sudo test ! -L "$trial_override"

check_install_rollback() (
    local scratch candidate service_digest candidate_digest error_file
    scratch=$(mktemp -d)
    trap 'rm -rf -- "$scratch"' EXIT
    candidate="$scratch/candidate"
    error_file="$scratch/install.log"
    mkdir -- "$candidate"
    cp -RP -- "$package/." "$candidate/"
    sed -i 's|^ExecStart=.*|ExecStart=/opt/crs-worker-trial/fixture-missing-executable|' "$candidate/$unit"
    service_digest=$(sha256sum -- "$candidate/$unit")
    sed -i "s/^[0-9a-f]\{64\}  crs-worker-trial\.service\$/${service_digest%% *}  crs-worker-trial.service/" "$candidate/SHA256SUMS"
    candidate_digest=$(sha256sum -- "$candidate/SHA256SUMS")
    bash "$tools_dir/Verify-WorkerTrialPackage.sh" "$candidate" "${candidate_digest%% *}"
    if sudo env LC_ALL=C bash "$tools_dir/Install-WorkerTrial.sh" "$candidate" "${candidate_digest%% *}" >"$error_file" 2>&1; then
        printf '不可启动的候选包通过了安装。\n' >&2
        exit 1
    fi
    if ! grep -q 'fixture-missing-executable' "$error_file"; then
        cat -- "$error_file" >&2
        exit 1
    fi
    for path in "$install" "/etc/$account" "/etc/systemd/system/$unit" "/etc/systemd/system/$unit.d" "/run/$account.installing" "$state"; do
        sudo test ! -e "$path"
        sudo test ! -L "$path"
    done
    if getent passwd "$account" >/dev/null || getent group "$account" >/dev/null; then
        printf '失败安装留下了试运行账号或组。\n' >&2
        exit 1
    fi
)
check_install_rollback

if [[ ${3:-} == --smtp || ${3:-} == --notifications ]]; then
    smtp_credential=/etc/credstore.encrypted/crs-worker-trial.smtp
    sudo test ! -e "$smtp_credential"
    sudo test ! -L "$smtp_credential"
    sudo install -d -m 0700 /etc/credstore.encrypted
    # 验证实际 systemd 解封和注册配置。保持禁用，验收不发送外部邮件。
    printf '{"Enabled":false}\n' | sudo /usr/bin/systemd-creds --with-key=host --name=crs-worker-trial.smtp encrypt - "$smtp_credential"
    sudo chmod 0600 "$smtp_credential"
fi
if [[ ${3:-} == --notifications ]]; then
    webhook_credential=/etc/credstore.encrypted/crs-worker-trial.webhook
    sudo test ! -e "$webhook_credential"
    sudo test ! -L "$webhook_credential"
    printf '{}\n' | sudo /usr/bin/systemd-creds --with-key=host --name=crs-worker-trial.webhook encrypt - "$webhook_credential"
    sudo chmod 0600 "$webhook_credential"
fi
sudo bash "$tools_dir/Install-WorkerTrial.sh" "$package" "$expected" "${install_options[@]}"
if sudo bash "$tools_dir/Install-WorkerTrial.sh" "$package" "$expected"; then
    printf '首装入口覆盖了已安装的试运行服务。\n' >&2
    exit 1
fi
sudo bash "$tools_dir/Verify-WorkerTrialPackage.sh" "$install" "$expected"
test "$(systemctl show --property=ActiveState --value "$unit")" = inactive
test "$(systemctl show -p DropInPaths --value "$unit")" = "$expected_override"
trap 'result=$?; if ((result)); then sudo journalctl -u "$unit" --no-pager -n 80; fi; sudo systemctl stop "$unit"; exit "$result"' EXIT

health() {
    sudo runuser -u "$account" -- env RUNTIME_DIRECTORY="$runtime" "$dotnet" "$worker" --health
}

wait_for_health() {
    local response pid deadline=$((SECONDS + 60))
    while ((SECONDS < deadline)); do
        pid=$(systemctl show --property=MainPID --value "$unit")
        if response=$(health 2>/dev/null) &&
            jq -e --argjson pid "$pid" '
                .Code == "Ok" and .Health.State == "Running" and .Health.ProcessId == $pid and
                ([.Plugins[].PluginId] | sort) == ["crs.heartbeat", "crs.national-team", "crs.xueqiu-watch"] and
                all(.Plugins[]; .State == "Started")' <<< "$response" >/dev/null; then
            return 0
        fi
        sleep 0.3
    done
    return 1
}

check_network() {
    local pid worker_net host_net
    test "$(systemctl show -p PrivateNetwork --value "$unit")" = "$private_network"
    pid=$(systemctl show -p MainPID --value "$unit")
    worker_net=$(sudo readlink "/proc/$pid/ns/net")
    host_net=$(sudo readlink /proc/1/ns/net)
    if [[ $private_network == yes ]]; then test "$worker_net" != "$host_net"
    else test "$worker_net" = "$host_net"; fi
}

uid=$(id -u "$account")
command_id=$(cat /proc/sys/kernel/random/uuid)
login() {
    sudo "$dotnet" "$worker" --xueqiu-login "$1" "$runtime" "$uid"
}
login_status() {
    jq -e --argjson configured "$1" '.Code == "Ok" and (.Payload | fromjson |
        keys == ["restrictedUntil", "updatedAt"] and ((.updatedAt != null) == $configured))' >/dev/null
}
control() {
    sudo "$dotnet" "$worker" --control "$runtime" "$uid"
}
receipt() {
    jq -nc --arg id "$(cat /proc/sys/kernel/random/uuid)" --arg related "$command_id" \
        '{ProtocolVersion:2,RequestId:$id,Command:"GetCommand",RelatedRequestId:$related}' | control
}
execution_id() {
    receipt | jq -er --arg id "$command_id" '
        select(.Code == "Ok" and .Receipt.RequestId == $id and
            .Receipt.State == "Completed" and .Receipt.Code == "Succeeded") |
        .Receipt.ExecutionId | select(type == "string" and length > 0)'
}
wait_for_execution() {
    local deadline=$((SECONDS + 30)) completed
    while ((SECONDS < deadline)); do
        if completed=$(execution_id); then
            printf '%s\n' "$completed"
            return 0
        fi
        sleep 1
    done
    return 1
}

sudo systemctl start "$unit"
wait_for_health
check_network
jq -nc --arg id "$(cat /proc/sys/kernel/random/uuid)" \
    '{ProtocolVersion:2,RequestId:$id,Command:"GetFailureNotices"}' | control |
    jq -e '.Code == "Ok" and .NextCursor == null and (.Payload | fromjson | length == 0)' >/dev/null
if ((${#install_options[@]} == 0)); then
    if forbidden=$(login status); then exit 1; fi
    jq -e '.Code == "Forbidden"' <<< "$forbidden" >/dev/null
fi
jq -nc --arg id "$command_id" \
    '{ProtocolVersion:2,RequestId:$id,Command:"RunNow",PluginId:"crs.heartbeat",JobId:"heartbeat"}' | \
    control | jq -e '.Code == "Accepted"' >/dev/null
saved_execution=$(wait_for_execution)

sudo systemctl restart "$unit"
wait_for_health
test "$(execution_id)" = "$saved_execution"

upgrade_workspace=$(mktemp -d)
trap 'result=$?; if ((result)); then sudo journalctl -u "$unit" --no-pager -n 80; fi; sudo systemctl stop "$unit"; rm -rf -- "$upgrade_workspace"; exit "$result"' EXIT
upgrade_candidate=$upgrade_workspace/candidate
mkdir -- "$upgrade_candidate"
cp -RP -- "$package/." "$upgrade_candidate/"
printf '升级验收候选\n' > "$upgrade_candidate/TRIAL_RELEASE_NOTE"
note_digest=$(sha256sum -- "$upgrade_candidate/TRIAL_RELEASE_NOTE")
printf '%s  TRIAL_RELEASE_NOTE\n' "${note_digest%% *}" >> "$upgrade_candidate/SHA256SUMS"
LC_ALL=C sort -k2,2 -o "$upgrade_candidate/SHA256SUMS" "$upgrade_candidate/SHA256SUMS"
upgrade_digest=$(sha256sum -- "$upgrade_candidate/SHA256SUMS")
upgrade_digest=${upgrade_digest%% *}
upgrade() { sudo bash "$tools_dir/Upgrade-WorkerTrial.sh" "$@"; }

sudo systemctl reset-failed "$unit"
if [[ -n $expected_override ]]; then
    # 额外覆盖和缺少已登记覆盖都必须在停服前拒绝。
    original_pid=$(systemctl show -p MainPID --value "$unit")
    upgrade_error=$upgrade_workspace/prepare.log
    sudo install -d -m 0755 "$trial_override"
    printf '[Service]\nRestartSec=10\n' | sudo tee "$trial_override/unexpected.conf" >/dev/null
    sudo systemctl daemon-reload
    if upgrade prepare "$upgrade_candidate" "$upgrade_digest" "$expected" >"$upgrade_error" 2>&1; then exit 1; fi
    grep -F 'systemd 联网覆盖与首装登记不符' "$upgrade_error"
    sudo rm -- "$trial_override/unexpected.conf"
    sudo rmdir -- "$trial_override"
    sudo mv -- "$online_override" "$online_override.saved"
    sudo systemctl daemon-reload
    if upgrade prepare "$upgrade_candidate" "$upgrade_digest" "$expected" >"$upgrade_error" 2>&1; then exit 1; fi
    grep -F 'systemd 联网覆盖与首装登记不符' "$upgrade_error"
    sudo mv -- "$online_override.saved" "$online_override"
    sudo systemctl daemon-reload
    test "$(execution_id)" = "$saved_execution"

    missing_profile=$online_profile
    expected_error='发行包或已安装的联网配置与受管配置不符'
    if [[ ${3:-} == --smtp ]]; then
        missing_profile=30-worker-smtp.conf
        expected_error='SMTP 覆盖与受管配置不符'
    fi
    if [[ ${3:-} == --notifications ]]; then
        missing_profile=40-worker-webhook.conf
        expected_error='Webhook 覆盖与受管配置不符'
    fi
    legacy_candidate=$upgrade_workspace/missing-profile
    cp -RP -- "$upgrade_candidate" "$legacy_candidate"
    rm -- "$legacy_candidate/$missing_profile"
    sed -i "/  $missing_profile\$/d" "$legacy_candidate/SHA256SUMS"
    legacy_digest=$(sha256sum -- "$legacy_candidate/SHA256SUMS")
    if upgrade prepare "$legacy_candidate" "${legacy_digest%% *}" "$expected" >"$upgrade_error" 2>&1; then exit 1; fi
    grep -F "$expected_error" "$upgrade_error"
    test "$(systemctl show -p MainPID --value "$unit")" = "$original_pid"
    test "$(execution_id)" = "$saved_execution"
fi
upgrade prepare "$upgrade_candidate" "$upgrade_digest" "$expected"
sudo systemctl start "$unit" || true
test "$(systemctl show -p MainPID --value "$unit")" = 0
test "$(systemctl show -p ConditionResult --value "$unit")" = no
upgrade restore-previous
test "$(execution_id)" = "$saved_execution"
check_network
sudo systemctl reset-failed "$unit"
# 使用已安装的维护入口。切换时该程序目录会移动，剩余校验必须继续运行。
sudo bash "$install/maintenance/Upgrade-WorkerTrial.sh" upgrade "$upgrade_candidate" "$upgrade_digest" "$expected"
test "$(execution_id)" = "$saved_execution"
test "$(systemctl show -p DropInPaths --value "$unit")" = "$expected_override"
check_network
sudo bash "$tools_dir/Verify-WorkerTrialPackage.sh" "$install" "$upgrade_digest"

if [[ ${3:-} == --scheduled ]]; then
    upgrade prepare-network online "$upgrade_digest"
    sudo systemctl start "$unit" || true
    test "$(systemctl show -p MainPID --value "$unit")" = 0
    if upgrade prepare "$upgrade_candidate" "$upgrade_digest" "$expected"; then exit 1; fi
    upgrade restore-network
    test "$(execution_id)" = "$saved_execution"
    check_network
    upgrade set-network online "$upgrade_digest"
    test "$(systemctl show -p DropInPaths --value "$unit")" = "$online_override"
    private_network=no
    check_network
    test "$(execution_id)" = "$saved_execution"
    upgrade set-network isolated "$upgrade_digest"
    private_network=yes
    check_network
    test "$(execution_id)" = "$saved_execution"
fi

if [[ ${3:-} == --smtp ]]; then
    upgrade set-network online "$upgrade_digest"
    test "$(systemctl show -p DropInPaths --value "$unit")" = "$online_override"
    test "$(execution_id)" = "$saved_execution"
    upgrade set-network online-smtp "$upgrade_digest"
    test "$(systemctl show -p DropInPaths --value "$unit")" = "$expected_override"
    check_network
    test "$(execution_id)" = "$saved_execution"
fi

if [[ ${3:-} == --notifications ]]; then
    upgrade set-network online-webhook "$upgrade_digest"
    test "$(systemctl show -p DropInPaths --value "$unit")" = "$online_override $webhook_override"
    test "$(execution_id)" = "$saved_execution"
    upgrade set-network online-smtp "$upgrade_digest"
    test "$(systemctl show -p DropInPaths --value "$unit")" = "$online_override $smtp_override"
    upgrade set-network online-smtp-webhook "$upgrade_digest"
    test "$(systemctl show -p DropInPaths --value "$unit")" = "$expected_override"
    check_network
    test "$(execution_id)" = "$saved_execution"
fi

sudo systemctl stop "$unit"
test "$(systemctl show --property=Result --value "$unit")" = success
sudo test ! -e "$runtime"
sudo test -s "$scheduling_state/scheduler-linux.db"

# 离线首装保留旧的覆盖验收；显式调度首装使用正式安装配置。
if (("${#install_options[@]}" == 0)); then
    sudo install -d -m 0755 "$trial_override"
    cat <<'UNIT' | sudo tee "$trial_override/scheduled-business.conf" >/dev/null
[Unit]
StartLimitBurst=5

[Service]
ExecStart=
ExecStart=dotnet /opt/crs-worker-trial/CRS.Worker.Service.Linux.dll --scheduled-business
UNIT
    sudo systemctl daemon-reload
fi
sudo systemctl start "$unit"
wait_for_health
check_network
health | jq -e 'any(.Health.Sources[]; .Source == "SSE" and .State == "Ready")' >/dev/null
login status | login_status false
if invalid=$(printf 'invalid-fixture\n' | login set); then exit 1; fi
jq -e '.Code == "InvalidXueqiuLogin" and .Payload == null' <<< "$invalid" >/dev/null
printf '%s\r\n' 'xq_a_token=linux-trial-auth-fixture+; xq_is_login=1; u=1' | login set | login_status true

plans() {
    jq -nc --arg id "$(cat /proc/sys/kernel/random/uuid)" --arg command "$1" --arg cursor "${2:-}" \
        '{ProtocolVersion:2,RequestId:$id,Command:$command,Cursor:(if $cursor == "" then null else $cursor end)}' | control
}
evidence_plan() {
    plans GetJobs | jq -ec '.Jobs[] | select(.PluginId == "crs.national-team" and .JobId == "evidence-integrity")'
}
evidence_history() {
    jq -nc --arg id "$(cat /proc/sys/kernel/random/uuid)" \
        '{ProtocolVersion:2,RequestId:$id,Command:"GetHistory",PluginId:"crs.national-team",JobId:"evidence-integrity"}' | control
}

cursor=
while :; do
    page=$(plans GetJobs "$cursor")
    jq -e 'all(.Jobs[]; .Enabled == false)' <<< "$page" >/dev/null
    cursor=$(jq -r '.NextCursor // empty' <<< "$page")
    if [[ -z "$cursor" ]]; then break; fi
done
plans GetPluginPlanOptions 'crs.xueqiu-watch:' | jq -e '
    any(.Jobs[]; .JobId == "refresh-stock-directory" and .Revision >= 1 and .Enabled == false) and
    any(.Jobs[]; .JobId == "discover-post-leads" and .Revision == 0)' >/dev/null
jq -nc --arg id "$(cat /proc/sys/kernel/random/uuid)" \
    '{ProtocolVersion:2,RequestId:$id,Command:"AddPluginPlan",PluginId:"crs.xueqiu-watch",JobId:"discover-post-leads",Cron:"0 15 9 * * ?",Payload:"Paused"}' | \
    control | jq -e '.Jobs[0] | .JobId == "discover-post-leads" and .Enabled == false' >/dev/null

command_id=$(cat /proc/sys/kernel/random/uuid)
jq -nc --arg id "$command_id" \
    '{ProtocolVersion:2,RequestId:$id,Command:"RunNow",PluginId:"crs.national-team",JobId:"evidence-integrity"}' | \
    control | jq -e '.Code == "Accepted"' >/dev/null
saved_execution=$(wait_for_execution)

revision=$(evidence_plan | jq -er '.Revision')
jq -nc --arg id "$(cat /proc/sys/kernel/random/uuid)" --argjson revision "$revision" \
    '{ProtocolVersion:2,RequestId:$id,Command:"ChangeSchedule",PluginId:"crs.national-team",JobId:"evidence-integrity",ExpectedRevision:$revision,Cron:"0 0 0 1 1 ? 2099"}' | \
    control | jq -e '.Code == "Ok"' >/dev/null
revision=$(evidence_plan | jq -er '.Revision')
jq -nc --arg id "$(cat /proc/sys/kernel/random/uuid)" --argjson revision "$revision" \
    '{ProtocolVersion:2,RequestId:$id,Command:"Resume",PluginId:"crs.national-team",JobId:"evidence-integrity",ExpectedRevision:$revision}' | \
    control | jq -e '.Code == "Ok"' >/dev/null

sudo systemctl restart "$unit"
wait_for_health
login status | login_status true
login clear | login_status false
test "$(execution_id)" = "$saved_execution"
evidence_plan | jq -e '.Enabled == true and .Cron == "0 0 0 1 1 ? 2099"' >/dev/null
plans GetJobs 'crs.xueqiu-watch:' | jq -e 'any(.Jobs[]; .JobId == "discover-post-leads" and .Enabled == false)' >/dev/null
startup_seen=false
for ((attempt=0; attempt<30; attempt++)); do
    if evidence_history | jq -e --arg saved "$saved_execution" '
        any(.History[]; .ExecutionId != $saved and .Result == "Succeeded")' >/dev/null; then
        startup_seen=true
        break
    fi
    sleep 1
done
test "$startup_seen" = true
sudo systemctl reset-failed "$unit"
sudo systemctl stop "$unit"
test "$(systemctl show --property=Result --value "$unit")" = success
sudo test -s "$state/scheduled-business/source-budgets.db"

# 候选指纹正确，但是插件索引不可读。验证跨过启动边界后只能保留并重试同一候选。
if (("${#install_options[@]}" == 0)); then
    sudo rm -f -- "$trial_override/scheduled-business.conf"
    sudo rmdir -- "$trial_override"
    sudo systemctl daemon-reload
fi
sudo systemctl start "$unit"
wait_for_health
sudo systemctl reset-failed "$unit"
broken_candidate=$upgrade_workspace/broken
mkdir -- "$broken_candidate"
cp -RP -- "$upgrade_candidate/." "$broken_candidate/"
printf 'invalid fixture\n' > "$broken_candidate/trusted-background-plugins.json"
broken_index=$(sha256sum -- "$broken_candidate/trusted-background-plugins.json")
sed -i "s/^[0-9a-f]\{64\}  trusted-background-plugins\.json\$/${broken_index%% *}  trusted-background-plugins.json/" "$broken_candidate/SHA256SUMS"
broken_digest=$(sha256sum -- "$broken_candidate/SHA256SUMS")
broken_digest=${broken_digest%% *}
if upgrade upgrade "$broken_candidate" "$broken_digest" "$upgrade_digest"; then exit 1; fi
test "$(sudo head -n 1 "$state-maintenance/transaction")" = Starting
sudo test -f "$state-maintenance/start-blocked"
if upgrade restore-previous; then exit 1; fi
sudo bash "$tools_dir/Verify-WorkerTrialPackage.sh" "$install" "$broken_digest"
