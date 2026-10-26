[CmdletBinding()]
param([switch]$PrepareOnly,[switch]$Execute)
$ErrorActionPreference = 'Stop'
if ($PrepareOnly -eq $Execute) { throw 'Choose exactly one of -PrepareOnly or -Execute.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$root = Join-Path $repo '.superpowers/sdd/2026-10-26-sonarqube/runner-acceptance'
$script = Join-Path $root 'acceptance-runner.py'
$archive = Join-Path $root 'runner.tar.gz'
$manifestPath = Join-Path $root 'manifest.json'
if ($PrepareOnly) {
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    Copy-Item (Join-Path $PSScriptRoot 'acceptance-runner.py') $script
    Copy-Item (Join-Path $repo 'build/release/linux/musl/v8-ci') (Join-Path $root 'v8-ci')
    & tar.exe -czf $archive -C $root acceptance-runner.py v8-ci
    if ($LASTEXITCODE -ne 0) { throw 'Runner archive preparation failed' }
    @{script_sha256=(Get-FileHash $script).Hash.ToLowerInvariant();
        archive_sha256=(Get-FileHash $archive).Hash.ToLowerInvariant();
        cli_sha256=(Get-FileHash (Join-Path $root 'v8-ci')).Hash.ToLowerInvariant();
        runner_id='fea3102a5cbfe8061de86de3ed96834c78770c7b6dd8667f907b3cd6a9520e6a'} |
        ConvertTo-Json | Set-Content -Encoding utf8 $manifestPath
    Get-Content $manifestPath
    exit 0
}
$manifest = Get-Content -Raw $manifestPath | ConvertFrom-Json
if ((Get-FileHash $script).Hash.ToLowerInvariant() -ne $manifest.script_sha256) { throw 'Prepared runner probe changed' }
if ((Get-FileHash $archive).Hash.ToLowerInvariant() -ne $manifest.archive_sha256) { throw 'Prepared runner archive changed' }
$packet = [Convert]::ToBase64String([IO.File]::ReadAllBytes($archive),[Base64FormattingOptions]::InsertLineBreaks)
$payload = @'
set -euo pipefail
umask 077
test "$(hostname)" = dockerman
test "$(id -u)" = 0
cd /srv/v8-ci-gitlab/work/sonar-acceptance-20261026
test -f analysis-token.json
test -f policy.json
base64 --decode > runner.tar.gz <<'V8_CI_RUNNER_PACKET'
'@
$payload += "`n$packet`nV8_CI_RUNNER_PACKET`n"
$payload += "printf '%s  runner.tar.gz\n' '" + $manifest.archive_sha256 + "' | sha256sum --check --status`n"
$payload += "tar -xzf runner.tar.gz`nchmod 755 v8-ci`npython3 acceptance-runner.py`nexit 0`n"
$payload = $payload.Replace("`r`n","`n")
$payload | & 'C:\WINDOWS\System32\OpenSSH\ssh.exe' -F NUL -T -o BatchMode=yes -o StrictHostKeyChecking=yes -o IdentitiesOnly=yes -o IdentityAgent=none -o PreferredAuthentications=publickey -o GlobalKnownHostsFile=NUL -o 'UserKnownHostsFile=C:/Users/Oleg/.codex/skills/docker/references/known_hosts' -o UpdateHostKeys=no -o ConnectTimeout=10 -i 'C:\Users\Oleg\.ssh\docker\ssh_dockerman' 'root@192.168.1.59' 'bash -se'
if ($LASTEXITCODE -ne 0) { throw "Runner probe stopped ($LASTEXITCODE); inspect before further mutations" }
