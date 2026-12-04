#!/usr/bin/env bash

# 调用者须在停服后持有 owner.lock。快照只覆盖状态树，服务凭据保留在原位置。
worker_snapshot_inventory() (
    export LC_ALL=C
    cd -P -- "$1" || exit 1
    local unsupported
    unsupported=$(find -P . \( ! -type d ! -type f -o -type f -links +1 \) -print -quit) || exit 1
    if [[ -n $unsupported ]]; then
        printf 'Worker 状态含链接或特殊文件，拒绝保全。\n' >&2
        exit 1
    fi
    find -P . -printf '%y:%U:%G:%m:%p\0' | sort -z || exit 1
    printf '\0'
    find -P . -type f -print0 | sort -z | xargs -0r sha256sum --zero --
)

worker_snapshot_create() {
    local state=$1 backup=$2
    mkdir -- "$backup" "$backup/data" || return 1
    worker_snapshot_inventory "$state" > "$backup/state.inventory" || return 1
    cp -a -- "$state/." "$backup/data/" || return 1
    worker_snapshot_verify "$state" "$backup" || return 1
    sync -f "$backup"
}

worker_snapshot_verify() (
    local state=$1 backup=$2 scratch
    [[ -d $backup/data && ! -L $backup/data && -f $backup/state.inventory && ! -L $backup/state.inventory ]] || exit 1
    scratch=$(mktemp -- "$backup/.check.XXXXXXXX") || exit 1
    trap 'rm -f -- "$scratch"' EXIT
    for tree in "$backup/data" "$state"; do
        worker_snapshot_inventory "$tree" > "$scratch" || exit 1
        cmp -s -- "$backup/state.inventory" "$scratch" || exit 1
    done
)
