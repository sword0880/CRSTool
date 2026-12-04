#!/usr/bin/env bash
set -euo pipefail

tools_dir=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")/../tools/background/linux" && pwd)
source "$tools_dir/WorkerTrialSnapshot.sh"
temp_root=$(realpath -- "${TMPDIR:-/tmp}")
scratch=$(mktemp -d "$temp_root/crs-worker-snapshot.XXXXXXXX")
scratch_path=$(realpath -e -- "$scratch")
[[ $scratch_path == "$temp_root"/crs-worker-snapshot.* && $scratch_path == "$scratch" && ! -L $scratch ]]
trap 'if [[ -d $scratch && ! -L $scratch && $(realpath -e -- "$scratch") == "$scratch_path" ]]; then rm -rf -- "$scratch"; fi' EXIT

state=$scratch/state
backup=$scratch/backup
mkdir -p "$state/plugins/empty" "$state/scheduled-business"
printf 'scheduler fixture\n' > "$state/scheduler-linux.db"
printf 'fixture source budget\n' > "$state/scheduled-business/source-budgets.db"
if [[ $(uname -s) == Linux ]]; then
    worker_snapshot_create "$state" "$backup"
else
    # Windows 上用同一份清单和复制逻辑验证文件一致性，sync -f 在 Ubuntu 单独执行。
    mkdir -p -- "$backup/data"
    worker_snapshot_inventory "$state" > "$backup/state.inventory"
    cp -a -- "$state/." "$backup/data/"
fi
worker_snapshot_verify "$state" "$backup"

printf 'new facts\n' >> "$state/scheduler-linux.db"
if worker_snapshot_verify "$state" "$backup"; then exit 1; fi
cp -- "$backup/data/scheduler-linux.db" "$state/"
worker_snapshot_verify "$state" "$backup"

rmdir -- "$state/plugins/empty"
if worker_snapshot_verify "$state" "$backup"; then exit 1; fi
mkdir -- "$state/plugins/empty"
worker_snapshot_verify "$state" "$backup"

printf 'tampered backup\n' >> "$backup/data/scheduled-business/source-budgets.db"
if worker_snapshot_verify "$state" "$backup"; then exit 1; fi
cp -- "$state/scheduled-business/source-budgets.db" "$backup/data/scheduled-business/"
worker_snapshot_verify "$state" "$backup"

ln -- "$state/scheduler-linux.db" "$state/scheduler-copy.db"
if worker_snapshot_inventory "$state" > /dev/null; then exit 1; fi
printf '停写快照的完整性及拒绝用例通过。\n'
