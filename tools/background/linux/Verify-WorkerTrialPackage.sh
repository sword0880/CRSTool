#!/usr/bin/env bash

worker_verify_trial_package() (
    set -euo pipefail
    export LC_ALL=C

    fail() { printf '%s\n' "$1" >&2; exit 1; }

    if [[ $# != 2 || ! $2 =~ ^[0-9a-fA-F]{64}$ ]]; then
        fail '用法：Verify-WorkerTrialPackage.sh <试运行包目录> <可信发行清单 SHA256>'
    fi
    expected=${2,,}
    [[ -d $1 && ! -L $1 ]] || fail '试运行包目录无效。'
    cd -P -- "$1" || fail '无法进入试运行包目录。'
    [[ -f SHA256SUMS && ! -L SHA256SUMS ]] || fail '缺少常规发行清单。'
    digest=$(sha256sum -- SHA256SUMS) || fail '无法读取发行清单指纹。'
    [[ ${digest%% *} == "$expected" ]] || fail '发行清单 SHA256 与可信指纹不符。'

    special=$(find -P . \( ! -type d ! -type f -o -type f -links +1 \) -print -quit) || fail '无法枚举试运行包。'
    [[ -z $special ]] || fail '试运行包包含链接或特殊文件。'

    entry='^[0-9a-f]{64}  [A-Za-z0-9_.+-]+(/[A-Za-z0-9_.+-]+)*$'
    listed=()
    while IFS= read -r line; do
        [[ $line =~ $entry ]] || fail '发行清单条目格式无效。'
        path=${line:66}
        case "/$path/" in */./*|*/../*|/SHA256SUMS/) fail '发行清单含无效路径。' ;; esac
        listed+=("$path")
    done < SHA256SUMS
    [[ ${#listed[@]} -gt 0 ]] || fail '发行清单为空。'
    actual=$(find -P . -type f ! -path './SHA256SUMS' -printf '%P\n' | sort) || fail '无法枚举发行清单对应文件。'
    [[ $(printf '%s\n' "${listed[@]}") == "$actual" ]] || fail '发行清单与包内文件清单不一致。'
    sha256sum --strict --quiet --check SHA256SUMS || fail '发行文件的 SHA256 不一致。'

    platform=$(< RELEASE_PLATFORM)
    case $platform in linux-x64|linux-arm64) ;; *) fail '发行目标架构无效。' ;; esac
    for required in CRS.Worker.Service.Linux.dll Runner/CRS.Worker.PluginRunner.dll \
        trusted-background-plugins.json crs-worker-trial.service "runtimes/$platform/native/libe_sqlcipher.so"; do
        [[ -f $required ]] || fail "缺少必要的发行文件：$required"
    done
    printf '发行包已通过完整性检查 (%s): %s\n' "$platform" "$expected"
)

if [[ ${BASH_SOURCE[0]} == "$0" ]]; then
    worker_verify_trial_package "$@"
fi
