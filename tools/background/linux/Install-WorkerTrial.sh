#!/usr/bin/env bash
set -euo pipefail
umask 077

fail() { printf '%s\n' "$1" >&2; exit 1; }
if [[ $# != 2 && ( $# != 3 || ${3:-} != --scheduled ) && ( $# != 6 || ${3:-} != --restore ) ]]; then
    fail '用法：Install-WorkerTrial.sh <试运行包目录> <可信 Linux 指纹> [--scheduled | --restore <暂存目录> <恢复包标识> <可信 Windows 指纹>]'
fi
[[ $EUID == 0 ]] || fail '请以本机 root 身份安装试运行服务。'
restoring=false
mode=--offline-business
if [[ ${3:-} == --scheduled || ${3:-} == --restore ]]; then mode=--scheduled-business; fi
if [[ $# == 6 ]]; then
    restoring=true
    [[ -d $4 && ! -L $4 && ! -t 0 ]] || fail '恢复需要独立的暂存目录及从标准输入提供的恢复秘密。'
    restore_source=$(realpath -e -- "$4")
fi

tools_dir=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
[[ -d $1 && ! -L $1 ]] || fail '试运行包目录无效。'
package=$(realpath -e -- "$1")
expected=$2
bash "$tools_dir/Verify-WorkerTrialPackage.sh" "$package" "$expected"

account=crs-worker-trial
unit=$account.service
program=/opt/$account
config=/etc/$account
state=/var/lib/$account
maintenance=$state-maintenance
unit_path=/etc/systemd/system/$unit
lock=/run/$account.installing
mkdir -- "$lock" || fail '另一个安装进程正在运行，或有未核查的安装现场。'
staging=
unit_staging=
created_user=false
created_config=false
installed_program=false
installed_unit=false
installed_state=false
created_maintenance=false
restore_work=
committed=false

cleanup() {
    local result=$?
    set +e
    if ! $committed; then
        if $installed_unit; then
            rm -f -- "$unit_path"
            systemctl daemon-reload
        fi
        if $installed_program; then mv -T -- "$program" "$staging"; fi
        if $installed_state; then mv -T -- "$state" "$restore_work/prepared/state"; fi
        if $created_config; then
            rm -f -- "$config/worker-sqlcipher.cred" "$config/worker-sqlcipher.key" "$config/worker-mode.env"
            rmdir -- "$config"
        fi
        if $created_maintenance && [[ ! -e $unit_path && ! -e $state ]]; then
            rm -f -- "$maintenance/start-blocked" "$maintenance/restore-audit.json"
            rmdir -- "$maintenance"
        fi
        if $created_user && userdel "$account" && getent group "$account" >/dev/null; then
            groupdel "$account"
        fi
    fi
    # 只清理由本次 mktemp 在 /opt 内创建的暂存目录。状态库由服务单独管理。
    if [[ $staging == /opt/.crs-worker-trial.* && -d $staging && ! -L $staging ]]; then
        rm -rf -- "$staging"
    fi
    if [[ -n $unit_staging ]]; then rm -f -- "$unit_staging"; fi
    if [[ $restore_work == /var/lib/.crs-worker-restore.* && -d $restore_work && ! -L $restore_work ]]; then
        rm -rf -- "$restore_work"
    fi
    rmdir -- "$lock"
    exit "$result"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

for path in "$program" "$config" "$unit_path" "$unit_path.d" "/run/$account" "$state" \
    "$maintenance" "/opt/.$account-upgrades"; do
    [[ ! -e $path && ! -L $path ]] || fail "已有试运行文件或状态，请先核查：$path"
done
if getent passwd "$account" >/dev/null || getent group "$account" >/dev/null || systemctl cat "$unit" >/dev/null 2>&1; then
    fail '试运行账号或服务已存在。此入口用于首次安装。'
fi

staging=$(mktemp -d /opt/.crs-worker-trial.XXXXXXXX)
cp -RP --no-preserve=ownership,mode -- "$package/." "$staging/"
bash "$tools_dir/Verify-WorkerTrialPackage.sh" "$staging" "$expected"
platform=$(< "$staging/RELEASE_PLATFORM")
case "$(uname -m):$platform" in x86_64:linux-x64|aarch64:linux-arm64) ;; *) fail '试运行包的目标架构与本机不符。' ;; esac
encrypted=true
if ! grep -Fxq 'LoadCredentialEncrypted=worker-sqlcipher.key:/etc/crs-worker-trial/worker-sqlcipher.cred' "$staging/$unit"; then
    if $restoring || ! grep -Fxq 'LoadCredential=worker-sqlcipher.key:/etc/crs-worker-trial/worker-sqlcipher.key' "$staging/$unit"; then
        fail '候选包的服务凭据格式与本次安装不兼容。'
    fi
    encrypted=false
fi
if [[ $mode == --scheduled-business ]] &&
    { ! $encrypted || ! grep -Fxq 'EnvironmentFile=/etc/crs-worker-trial/worker-mode.env' "$staging/$unit"; }; then
    fail '候选包的 systemd 单元不支持业务调度模式。'
fi
find -P "$staging" -type d -exec chmod 0755 {} +
find -P "$staging" -type f -exec chmod 0644 {} +

if $restoring; then
    restore_work=$(mktemp -d /var/lib/.crs-worker-restore.XXXXXXXX)
    mkdir -- "$restore_work/from" "$restore_work/prepared"
    cp -RP --no-preserve=ownership,mode -- "$restore_source/." "$restore_work/from/"
    dotnet "$staging/CRS.Worker.Service.Linux.dll" --prepare-windows-restore "$restore_work/from" "$5" "$6" "$restore_work/prepared" "$expected"
    [[ -s $restore_work/prepared/restore-audit.json && -s $restore_work/prepared/worker-sqlcipher.cred &&
        -f $restore_work/prepared/state/restore-pending && -f $restore_work/prepared/state/scheduled-business/restore-pending ]] || fail '恢复准备未完整提交。'
    mkdir -m 0700 -- "$maintenance"
    created_maintenance=true
    touch -- "$maintenance/start-blocked"
    sync -f "$maintenance"
fi

useradd --system --user-group --no-create-home --shell /usr/sbin/nologin "$account"
created_user=true
mkdir -m 0700 -- "$config"
created_config=true
if $restoring; then
    install -m 0600 "$restore_work/prepared/worker-sqlcipher.cred" "$config/worker-sqlcipher.cred"
    install -m 0600 "$restore_work/prepared/restore-audit.json" "$maintenance/restore-audit.json"
    printf 'CRS_WORKER_MODE=%s\n' "$mode" > "$config/worker-mode.env"
    chown -R -- "$account:$account" "$restore_work/prepared/state"
    mv -nT -- "$restore_work/prepared/state" "$state"
    [[ ! -e $restore_work/prepared/state ]] || fail '状态目录在安装期间出现。'
    installed_state=true
elif $encrypted; then
    head -c 32 /dev/urandom | /usr/bin/systemd-creds --with-key=host --name=worker-sqlcipher.key encrypt - "$config/worker-sqlcipher.cred"
    chmod 0600 -- "$config/worker-sqlcipher.cred"
    printf 'CRS_WORKER_MODE=%s\n' "$mode" > "$config/worker-mode.env"
else
    install -m 0600 /dev/null "$config/worker-sqlcipher.key"
    dd if=/dev/urandom of="$config/worker-sqlcipher.key" bs=32 count=1 iflag=fullblock status=none
fi
mv -nT -- "$staging" "$program"
[[ ! -e $staging ]] || fail '程序目录在安装期间出现。'
installed_program=true

systemd-analyze verify "$program/$unit"
unit_staging=$(mktemp /etc/systemd/system/.crs-worker-trial.XXXXXXXX)
install -m 0644 "$program/$unit" "$unit_staging"
mv -nT -- "$unit_staging" "$unit_path"
[[ ! -e $unit_staging ]] || fail '服务定义在安装期间出现。'
installed_unit=true
systemctl daemon-reload
[[ $(systemctl show --property=FragmentPath --value "$unit") == "$unit_path" ]] || fail 'systemd 未识别已安装的服务定义。'
[[ -z $(systemctl show --property=DropInPaths --value "$unit") ]] || fail '存在预先配置的服务覆盖，请先核查。'
if $restoring; then
    rm -- "$state/restore-pending" "$state/scheduled-business/restore-pending"
    sync -f "$state" "$program" "$config" "$unit_path" "$maintenance"
fi
committed=true
if $restoring; then
    rm -- "$maintenance/start-blocked"
    sync -f "$maintenance"
    printf '历史数据已经安装，核对回执：%s\n' "$maintenance/restore-audit.json"
fi
printf '已安装试运行服务 %s，发行清单 SHA256 %s。\n' "$unit" "${expected,,}"
