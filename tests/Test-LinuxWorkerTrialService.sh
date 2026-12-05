#!/usr/bin/env bash
set -euo pipefail

package=$(realpath -- "${1:?需要已打包的 Linux Worker}")
expected=${2:?需要可信发行清单 SHA256}
tools_dir=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")/../tools/background/linux" && pwd)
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
case ${3:-} in
    '') ;;
    --scheduled) install_options=(--scheduled); scheduling_state=$state/scheduled-business ;;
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
    for path in "$install" "/etc/$account" "/etc/systemd/system/$unit" "/run/$account.installing" "$state"; do
        sudo test ! -e "$path"
        sudo test ! -L "$path"
    done
    if getent passwd "$account" >/dev/null || getent group "$account" >/dev/null; then
        printf '失败安装留下了试运行账号或组。\n' >&2
        exit 1
    fi
)
check_install_rollback

sudo bash "$tools_dir/Install-WorkerTrial.sh" "$package" "$expected" "${install_options[@]}"
if sudo bash "$tools_dir/Install-WorkerTrial.sh" "$package" "$expected"; then
    printf '首装入口覆盖了已安装的试运行服务。\n' >&2
    exit 1
fi
sudo bash "$tools_dir/Verify-WorkerTrialPackage.sh" "$install" "$expected"
test "$(systemctl show --property=ActiveState --value "$unit")" = inactive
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

uid=$(id -u "$account")
command_id=$(cat /proc/sys/kernel/random/uuid)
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
upgrade prepare "$upgrade_candidate" "$upgrade_digest" "$expected"
sudo systemctl start "$unit" || true
test "$(systemctl show -p MainPID --value "$unit")" = 0
test "$(systemctl show -p ConditionResult --value "$unit")" = no
upgrade restore-previous
test "$(execution_id)" = "$saved_execution"
sudo systemctl reset-failed "$unit"
upgrade upgrade "$upgrade_candidate" "$upgrade_digest" "$expected"
test "$(execution_id)" = "$saved_execution"
sudo bash "$tools_dir/Verify-WorkerTrialPackage.sh" "$install" "$upgrade_digest"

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
test "$(systemctl show -p PrivateNetwork --value "$unit")" = yes
health | jq -e 'any(.Health.Sources[]; .Source == "SSE" and .State == "Ready")' >/dev/null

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
