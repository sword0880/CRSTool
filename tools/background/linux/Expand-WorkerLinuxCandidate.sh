#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C
umask 077

fail() { printf '%s\n' "$1" >&2; exit 1; }

if [[ $# != 5 || ! $4 =~ ^[0-9a-fA-F]{64}$ ]]; then
    fail '用法：Expand-WorkerLinuxCandidate.sh <候选压缩包> <签名回执> <CMS 签名> <可信发布者证书 SHA256> <新目录>'
fi
for file in "$1" "$2" "$3"; do
    [[ -f $file && ! -L $file ]] || fail '签名候选的输入必须为常规文件。'
done
[[ $(stat -c %s -- "$2") -le 1024 && $(stat -c %s -- "$3") -le 65536 ]] || fail '签名回执或签名长度无效。'
archive=$(realpath -e -- "$1")
receipt=$(realpath -e -- "$2")
signature=$(realpath -e -- "$3")
publisher=${4,,}
output=$(realpath -e -- "$(dirname -- "$5")")/$(basename -- "$5")
[[ ! -e $output && ! -L $output ]] || fail '需要新的候选展开目录。'
tools=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
work=$(mktemp -d -- "${output%/*}/.crs-candidate.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT

# OpenSSL 校验系统信任链。代码签名用途及实际签发者必须另外匹配。
openssl cms -verify -binary -inform DER -in "$signature" -content "$receipt" \
    -purpose any -auth_level 2 -verify_retcode -signer "$work/signer.pem" -out "$work/verified.txt"
[[ $(grep -c '^-----BEGIN CERTIFICATE-----$' "$work/signer.pem") == 1 ]] || fail '发行签名须有且只有一个签发者。'
actual=$(openssl x509 -in "$work/signer.pem" -outform DER | sha256sum)
[[ ${actual%% *} == "$publisher" ]] || fail '发行签名发布者与可信证书指纹不符。'
openssl x509 -in "$work/signer.pem" -noout -ext extendedKeyUsage |
    grep -Eq '(^|[[:space:],])Code Signing([[:space:],]|$)' || fail '发布者证书缺少代码签名用途。'

mapfile -t fields < "$work/verified.txt"
if [[ ${#fields[@]} != 6 || ${fields[0]} != 'format=crs-linux-candidate-1' || ${fields[1]} != 'platform=linux-x64' ||
    ! ${fields[2]} =~ ^version=[0-9]+\.[0-9]+\.[0-9]+$ || ! ${fields[3]} =~ ^commit=[0-9a-f]{40}$ ||
    ! ${fields[4]} =~ ^archive_sha256=[0-9a-f]{64}$ || ! ${fields[5]} =~ ^manifest_sha256=[0-9a-f]{64}$ ]]; then
    fail '候选签名回执格式或架构不符。'
fi

# 校验并展开同一私有副本，避免验证后重新打开可替换的下载文件。
cp -- "$archive" "$work/candidate.tar.gz"
actual=$(sha256sum -- "$work/candidate.tar.gz")
[[ ${actual%% *} == "${fields[4]#*=}" ]] || fail '候选压缩包与签名回执不符。'
mkdir -- "$work/package"
tar -xzf "$work/candidate.tar.gz" --no-same-owner --no-same-permissions -C "$work/package"
bash "$tools/Verify-WorkerTrialPackage.sh" "$work/package" "${fields[5]#*=}"
[[ $(< "$work/package/RELEASE_PLATFORM") == linux-x64 ]] || fail '候选包架构与签名回执不符。'
mv --no-clobber -T -- "$work/package" "$output"
[[ ! -e $work/package ]] || fail '候选展开目录已经存在。'
printf '%s\n' "${fields[@]:1}"
