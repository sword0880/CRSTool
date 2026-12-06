#!/usr/bin/env bash
set -euo pipefail

source=$(realpath -- "${1:?需要已打包的 Linux Worker}")
expected=${2:?需要可信发行清单 SHA256}
verifier=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")/../tools/background/linux" && pwd)/Verify-WorkerTrialPackage.sh
bash "$verifier" "$source" "$expected"

# 先用检出的受信验证器验包，再运行包内同版本验证器。
for script in Install-WorkerTrial.sh Upgrade-WorkerTrial.sh Verify-WorkerTrialPackage.sh \
    WorkerTrialNetwork.sh WorkerTrialNetworkTransaction.sh WorkerTrialSnapshot.sh; do
    bash -n "$source/maintenance/$script"
    diff -u --strip-trailing-cr -- "${verifier%/*}/$script" "$source/maintenance/$script"
done
bash "$source/maintenance/Verify-WorkerTrialPackage.sh" "$source" "$expected"

temporary_root=$(realpath -- "${TMPDIR:-/tmp}")
fixture=$(mktemp -d "$temporary_root/crs-worker-package.XXXXXXXX")
fixture_path=$(realpath -e -- "$fixture")
[[ $fixture_path == "$temporary_root"/crs-worker-package.* && $fixture_path == "$fixture" && ! -L $fixture ]]
trap 'if [[ -d $fixture && ! -L $fixture && $(realpath -e -- "$fixture") == "$fixture_path" ]]; then rm -rf -- "$fixture"; fi' EXIT
cp -RP -- "$source/." "$fixture/"

reject() {
    local result
    if result=$(bash "$verifier" "$fixture" "$1" 2>&1); then
        printf '应拒绝的试运行包通过了验证：%s\n' "$2" >&2
        exit 1
    fi
    if [[ $result != *"$2"* ]]; then
        printf '拒绝原因不符：%s\n' "$result" >&2
        exit 1
    fi
}

printf '\n# changed\n' >> "$fixture/crs-worker-trial.service"
reject "$expected" '发行文件的 SHA256 不一致'
cp -- "$source/crs-worker-trial.service" "$fixture/"

printf '\n# changed\n' >> "$fixture/maintenance/Upgrade-WorkerTrial.sh"
reject "$expected" '发行文件的 SHA256 不一致'
cp -- "$source/maintenance/Upgrade-WorkerTrial.sh" "$fixture/maintenance/"

for override in 20-worker-online.conf 30-worker-smtp.conf 40-worker-webhook.conf; do
    if [[ -f $source/$override ]]; then
        printf '\nExecStart=/bin/false\n' >> "$fixture/$override"
        reject "$expected" '发行文件的 SHA256 不一致'
        cp -- "$source/$override" "$fixture/"
    fi
done

: > "$fixture/unlisted.dll"
reject "$expected" '发行清单与包内文件清单不一致'
rm -- "$fixture/unlisted.dll"

rm -- "$fixture/Runner/CRS.Worker.PluginRunner.dll"
reject "$expected" '发行清单与包内文件清单不一致'
cp -- "$source/Runner/CRS.Worker.PluginRunner.dll" "$fixture/Runner/"

if [[ $(uname -s) == Linux ]]; then
    ln -s crs-worker-trial.service "$fixture/linked.service"
    reject "$expected" '试运行包包含链接或特殊文件'
    rm -- "$fixture/linked.service"
fi
ln -- "$fixture/crs-worker-trial.service" "$fixture/linked.service"
reject "$expected" '试运行包包含链接或特殊文件'
rm -- "$fixture/linked.service"

printf '%064d  ../outside.dll\n' 0 >> "$fixture/SHA256SUMS"
reject "$expected" '发行清单 SHA256 与可信指纹不符'
replaced=$(sha256sum -- "$fixture/SHA256SUMS")
reject "${replaced%% *}" '发行清单含无效路径'
printf '试运行包的完整性及拒绝用例通过。\n'
