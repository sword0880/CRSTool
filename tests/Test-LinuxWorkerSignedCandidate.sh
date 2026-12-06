#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C
umask 077

archive=$(realpath -e -- "${1:?需要已验收的 Linux x64 候选压缩包}")
manifest=${2:?需要候选清单 SHA256}
tools=$(cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")/../tools/background" && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
cd -- "$work"
openssl req -x509 -newkey rsa:2048 -sha256 -nodes -days 2 -subj '/CN=CRS Release Test Root' \
    -addext 'basicConstraints=critical,CA:TRUE' -addext 'keyUsage=critical,keyCertSign,cRLSign' \
    -keyout root.key -out root.pem 2>/dev/null

make_certificate() {
    local name=$1 purpose=$2
    openssl req -new -newkey rsa:2048 -nodes -subj "/CN=$name" -keyout "$name.key" -out "$name.csr" 2>/dev/null
    printf 'basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature\nextendedKeyUsage=%s\n' "$purpose" > "$name.ext"
    openssl x509 -req -in "$name.csr" -CA root.pem -CAkey root.key -CAcreateserial -days 2 -sha256 \
        -extfile "$name.ext" -out "$name.pem" 2>/dev/null
}
fingerprint() {
    local digest
    digest=$(openssl x509 -in "$1" -outform DER | sha256sum)
    printf '%s\n' "${digest%% *}"
}
make_certificate code-signer codeSigning
make_certificate another-code-signer codeSigning
make_certificate tls-only serverAuth

# 测试根仅传给本进程及其子进程，不写系统信任库。
export SSL_CERT_FILE="$work/root.pem"
export CRS_SIGNATURE_TEST_ARCHIVE="$archive" CRS_SIGNATURE_TEST_MANIFEST="$manifest" CRS_SIGNATURE_TEST_TOOLS="$tools"
pwsh -NoProfile -NonInteractive -Command '
    $ErrorActionPreference="Stop"
    $cert=[System.Security.Cryptography.X509Certificates.X509Certificate2]::CreateFromPemFile(
        (Join-Path $PWD "code-signer.pem"),(Join-Path $PWD "code-signer.key"))
    try{
        $archive=$env:CRS_SIGNATURE_TEST_ARCHIVE
        $digest=(Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
        & (Join-Path $env:CRS_SIGNATURE_TEST_TOOLS "New-LinuxWorkerCandidateSignature.ps1") `
            -Archive $archive -ArchiveSha256 $digest -ManifestSha256 $env:CRS_SIGNATURE_TEST_MANIFEST `
            -Commit ("a"*40) -Version "2.0.0" -Certificate $cert -OutputDirectory signed
    }finally{$cert.Dispose()}
'

verify() { bash "$tools/linux/Expand-WorkerLinuxCandidate.sh" "$@"; }
must_reject() {
    local expected=$1 destination=${!#}
    shift
    if verify "$@" >"$work/rejection.log" 2>&1; then
        printf '候选验证错误接受了 %s。\n' "$destination" >&2
        return 1
    fi
    test ! -e "$destination"
    grep -Fq "$expected" "$work/rejection.log"
}
data=$work/signed/linux-candidate.txt
signature=$data.p7s
publisher=$(fingerprint code-signer.pem)
verify "$archive" "$data" "$signature" "$publisher" "$work/verified"
test ! -e "$work/verified/linux-candidate.txt"

must_reject '发布者与可信证书指纹不符' "$archive" "$data" "$signature" "$(fingerprint another-code-signer.pem)" "$work/wrong-pin"
cp -- "$archive" changed.tar.gz
printf '\000' >> changed.tar.gz
must_reject '候选压缩包与签名回执不符' "$work/changed.tar.gz" "$data" "$signature" "$publisher" "$work/changed-archive"
sed 's/^version=.*/version=7.8.9/' "$data" > changed.txt
must_reject 'CMS Verification failure' "$archive" "$work/changed.txt" "$signature" "$publisher" "$work/changed-receipt"
sed 's/^manifest_sha256=.*/manifest_sha256=0000000000000000000000000000000000000000000000000000000000000000/' "$data" > wrong-manifest.txt
openssl cms -sign -binary -in wrong-manifest.txt -signer code-signer.pem -inkey code-signer.key -md sha256 -outform DER -out wrong-manifest.p7s
must_reject '发行清单 SHA256 与可信指纹不符' "$archive" "$work/wrong-manifest.txt" "$work/wrong-manifest.p7s" "$publisher" "$work/wrong-manifest"
SSL_CERT_FILE=/etc/ssl/certs/ca-certificates.crt \
    must_reject 'CMS Verification failure' "$archive" "$data" "$signature" "$publisher" "$work/untrusted-ca"

openssl cms -sign -binary -in "$data" -signer tls-only.pem -inkey tls-only.key -md sha256 -outform DER -out tls-only.p7s
must_reject '证书缺少代码签名用途' "$archive" "$data" "$work/tls-only.p7s" "$(fingerprint tls-only.pem)" "$work/tls-certificate"
printf 'Linux 候选签名及拒绝用例通过。\n'
