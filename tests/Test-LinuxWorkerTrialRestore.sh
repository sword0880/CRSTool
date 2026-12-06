#!/usr/bin/env bash
set -euo pipefail

package=$(realpath -e -- "${1:?需要 Linux 试运行包}")
target=${2:?需要可信 Linux 发行指纹}
fixture=$(realpath -e -- "${3:?需要恢复夹具目录}")
trusted_tools=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")/../tools/background/linux" && pwd)
bash "$trusted_tools/Verify-WorkerTrialPackage.sh" "$package" "$target"
tools_dir=$package/maintenance
bundle=$(< "$fixture/bundle-id")
source_release=$(< "$fixture/windows-source-sha256")
account=crs-worker-trial
unit=$account.service
runtime=/run/$account
worker=/opt/$account/CRS.Worker.Service.Linux.dll
receipt=/var/lib/$account-maintenance/restore-audit.json
dotnet=$(command -v dotnet)
network_options=()
private_network=yes
case ${4:-} in
    '') ;;
    --online) network_options=(--online); private_network=no ;;
    *) printf '未知的恢复联网选项。\n' >&2; exit 2 ;;
esac

restore() {
    sudo bash "$tools_dir/Install-WorkerTrial.sh" "$package" "$target" --restore "$fixture/staged" "$bundle" "$source_release" "${network_options[@]}"
}
if head -c 32 /dev/urandom | restore; then exit 1; fi
sudo test ! -e "/var/lib/$account"
sudo test ! -e "/etc/$account"
sudo test ! -e "/etc/systemd/system/$unit.d"
if getent passwd "$account" >/dev/null; then exit 1; fi
restore < "$fixture/fixture-secret"
trap 'result=$?; if ((result)); then sudo journalctl -u "$unit" --no-pager -n 80; fi; sudo systemctl stop "$unit"; exit "$result"' EXIT
test "$(systemctl show -p ActiveState --value "$unit")" = inactive
sudo test -s "/etc/$account/worker-sqlcipher.cred"
sudo test ! -e "/etc/$account/worker-sqlcipher.key"
sudo cat "$receipt" | jq -e '.Staging.SourceAudit.Facts.EnabledPlans == 1 and .Staging.SourceAudit.Facts.PendingCommands == 2 and
    .RestoredFacts.EnabledPlans == 0 and .RestoredFacts.PendingCommands == 0 and .RestoredFacts.ExecutionRows == 2 and
    .RestoredFacts.BudgetRows == .Staging.SourceAudit.Facts.BudgetRows and
    .RestoredFacts.PostLeads == .Staging.SourceAudit.Facts.PostLeads and
    .RestoredFacts.MarketFetches == .Staging.SourceAudit.Facts.MarketFetches and
    .RestoredFacts.UnresolvedEvidenceHashes == .Staging.SourceAudit.Facts.UnresolvedEvidenceHashes' >/dev/null
if restore < "$fixture/fixture-secret"; then exit 1; fi

uid=$(id -u "$account")
health() {
    local reply pid deadline=$((SECONDS + 60))
    while ((SECONDS < deadline)); do
        pid=$(systemctl show -p MainPID --value "$unit")
        if reply=$(sudo runuser -u "$account" -- env RUNTIME_DIRECTORY="$runtime" "$dotnet" "$worker" --health 2>/dev/null) &&
            jq -e --argjson pid "$pid" '.Code == "Ok" and .Health.State == "Running" and .Health.ProcessId == $pid and
                ([.Plugins[].PluginId] | sort) == ["crs.heartbeat", "crs.national-team", "crs.xueqiu-watch"] and
                all(.Plugins[]; .State == "Started")' <<< "$reply" >/dev/null; then return 0; fi
        sleep 1
    done
    return 1
}
request() {
    jq -nc --arg id "$(cat /proc/sys/kernel/random/uuid)" --arg command "$1" --arg payload "${2:-}" \
        '{ProtocolVersion:2,RequestId:$id,Command:$command,Payload:(if $payload=="" then null else $payload end)}' |
        sudo "$dotnet" "$worker" --control "$runtime" "$uid"
}
check_facts() {
    local archived published pid worker_net host_net execution
    test "$(systemctl show -p PrivateNetwork --value "$unit")" = "$private_network"
    pid=$(systemctl show -p MainPID --value "$unit")
    worker_net=$(sudo readlink "/proc/$pid/ns/net")
    host_net=$(sudo readlink /proc/1/ns/net)
    if [[ $private_network == yes ]]; then test "$worker_net" != "$host_net"
    else test "$worker_net" = "$host_net"; fi
    sudo "$dotnet" "$worker" --xueqiu-login status "$runtime" "$uid" |
        jq -e '.Code == "Ok" and (.Payload | fromjson | keys == ["restrictedUntil", "updatedAt"] and .updatedAt == null)' >/dev/null
    request GetJobs | jq -e 'any(.Jobs[]; .PluginId == "crs.national-team" and .JobId == "evidence-integrity" and .Enabled == false)' >/dev/null
    request GetHistory | jq -e '(.History | length) == 2 and any(.History[];
        .PluginId == "crs.national-team" and .JobId == "evidence-integrity" and .Result == "Interrupted")' >/dev/null
    execution=$(request GetFailureNotices | jq -er 'select(.Code == "Ok" and .NextCursor == null) | .Payload | fromjson |
        select(length == 1 and .[0].PluginId == "crs.national-team" and .[0].JobId == "evidence-integrity" and
            .[0].Result == "AccessBlocked" and (.[0] | keys == ["At","ExecutionId","JobId","PluginId","Result"])) | .[0].ExecutionId')
    request GetHistory | jq -e --arg id "$execution" 'any(.History[]; .ExecutionId == $id and .Result == "AccessBlocked")' >/dev/null
    request GetEtfWatchlist | jq -e '.Code == "Ok" and ((.Payload|fromjson|.Items|fromjson|length)>0)' >/dev/null
    request GetXueqiuAuthors | jq -e '.Code == "Ok" and ((.Payload|fromjson|.authors|length)>0)' >/dev/null
    archived=$(sudo cat "$receipt" | jq -er '.RestoredFacts.PostLeads')
    if ((archived > 0)); then
        published=$(request GetXueqiuLeads all | jq -er '.Payload | fromjson | .leads.rows[0].publishedAt[:10]')
        request GetXueqiuLeads "$published" |
            jq -e --arg date "$published" '.Code == "Ok" and (.Payload|fromjson|.leads|.appliedPublishedOn==$date and .total>0)' >/dev/null
    fi
}
sudo systemctl start "$unit"
health
check_facts
sudo systemctl restart "$unit"
health
check_facts
sudo systemctl stop "$unit"
test "$(systemctl show -p Result --value "$unit")" = success
