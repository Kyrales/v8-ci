[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [string]$CredentialEnvFile = (Join-Path $PSScriptRoot '../v8_ci_gitlab/.env'),
    [int]$RunnerId = 1
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = (Resolve-Path $PSScriptRoot).Path
$cargoToml = Join-Path $repo 'Cargo.toml'
$binary = Join-Path $repo 'build/release/linux/musl/v8-ci'
$plink = 'C:\Program Files\PuTTY\plink.exe'
$pscp = 'C:\Program Files\PuTTY\pscp.exe'
$privateKey = 'C:\Yandex.Disk\My_doc\ssh_dockerman.ppk'
$hostKey = 'SHA256:DZdtGb22EYEQ/DWq7LVYvn+ptnZxGmRxezfhZqGaUVY'
$server = 'root@192.168.1.59'

function Invoke-Native([string]$File, [string[]]$Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $File"
    }
}

foreach ($path in @($plink, $pscp, $privateKey)) {
    if (-not (Test-Path -LiteralPath $path)) { throw "Required file not found: $path" }
}

$match = Select-String -Path $cargoToml -Pattern '^version\s*=\s*"([^"]+)"' | Select-Object -First 1
if (-not $match) { throw 'Could not determine version from Cargo.toml.' }
$version = $match.Matches[0].Groups[1].Value
if ($version -notmatch '^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$') { throw "Invalid version: $version" }

$branch = (& git -C $repo branch --show-current).Trim()
if ($LASTEXITCODE -ne 0 -or -not $branch) { throw 'The repository must be on a named branch.' }
$commit = (& git -C $repo rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0) { throw 'Could not determine the current commit.' }

Write-Host "Building v8-ci $version from $branch ($commit)..."
if (-not $SkipBuild) { & (Join-Path $repo 'build-release.ps1') -Version $version }
if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }
if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) { throw "Linux musl binary not found: $binary" }

$sha256 = (Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash.ToLowerInvariant()
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$upload = "/srv/v8-ci-gitlab/tools/v8-ci.upload-$stamp"

$remoteScript = @'
set -eu
bin=/srv/v8-ci-gitlab/tools/v8-ci
manifest=/srv/v8-ci-gitlab/tools/v8-ci-release.properties
container=v8-ci-gitlab-runner-1
upload=__UPLOAD__
expected_version=__VERSION__
expected_sha=__SHA256__
stamp=__STAMP__
manifest_new="${manifest}.new-${stamp}"
current_version=$($bin --version)
current_version=${current_version#v8-ci }
current_sha=$(sha256sum "$bin")
current_sha=${current_sha%% *}
backup_bin="${bin}.backup-${current_version}-${stamp}"
backup_manifest="${manifest}.backup-${current_version}-${stamp}"
backed=0

finish() {
    rc=$?
    trap - EXIT
    set +e
    rm -f -- "$upload" "$manifest_new"
    if [ "$rc" -ne 0 ] && [ "$backed" -eq 1 ]; then
        echo "Deployment failed; restoring v8-ci ${current_version}." >&2
        if ! (
        cp -a -- "$backup_bin" "${bin}.rollback" || exit 1
        mv -Tf -- "${bin}.rollback" "$bin" || exit 1
        if [ -f "$backup_manifest" ]; then
            cp -a -- "$backup_manifest" "${manifest}.rollback" || exit 1
            mv -Tf -- "${manifest}.rollback" "$manifest" || exit 1
        else
            rm -f -- "$manifest" || exit 1
        fi
        [ "$(sha256sum "$bin" | cut -d ' ' -f 1)" = "$current_sha" ] || exit 1
        [ "$($bin --version)" = "v8-ci $current_version" ] || exit 1
        ); then
            echo "ROLLBACK FAILED: inspect binary and manifest before resuming runner." >&2
            exit 99
        fi
    fi
    exit "$rc"
}
trap finish EXIT

[ -f "$upload" ]
[ ! -e "$manifest_new" ]
[ ! -e "$backup_bin" ]
[ ! -e "$backup_manifest" ]
actual_sha=$(sha256sum "$upload")
actual_sha=${actual_sha%% *}
[ "$actual_sha" = "$expected_sha" ]
chmod 0755 "$upload"
chown root:root "$upload"
[ "$($upload --version)" = "v8-ci $expected_version" ]
if [ -f "$manifest" ]; then
    [ "$(grep -c "^version=v${current_version}$" "$manifest")" -eq 1 ]
fi
[ "$(docker inspect "$container" --format '{{.State.Running}}')" = true ]
started_before=$(docker inspect "$container" --format '{{.State.StartedAt}}')

cp -a -- "$bin" "$backup_bin"
if [ -f "$manifest" ]; then cp -a -- "$manifest" "$backup_manifest"; fi
backed=1
printf 'version=v%s\nsha256=%s\n' "$expected_version" "$expected_sha" > "$manifest_new"
mv -Tf -- "$upload" "$bin"
mv -Tf -- "$manifest_new" "$manifest"

[ "$($bin --version)" = "v8-ci $expected_version" ]
installed_sha=$(sha256sum "$bin")
installed_sha=${installed_sha%% *}
[ "$installed_sha" = "$expected_sha" ]
[ "$(grep -c "^version=v${expected_version}$" "$manifest")" -eq 1 ]
[ "$(docker inspect "$container" --format '{{.State.Running}}')" = true ]
started_after=$(docker inspect "$container" --format '{{.State.StartedAt}}')
[ "$started_before" = "$started_after" ]

trap - EXIT
printf 'Installed: %s\nSHA-256: %s\nBackup: %s\nManifest backup: %s\nRunner started: %s\n' \
    "$($bin --version)" "$installed_sha" "$backup_bin" "$backup_manifest" "$started_after"
'@
$remoteScript = $remoteScript.Replace('__UPLOAD__', $upload).
    Replace('__VERSION__', $version).
    Replace('__SHA256__', $sha256).
    Replace('__STAMP__', $stamp)
$encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($remoteScript))
$remoteCommand = "printf '%s' '$encoded' | base64 -d | bash"

Write-Host 'Installing atomically without stopping the runner...'
$credentials = @{}
Get-Content -LiteralPath $CredentialEnvFile | ForEach-Object {
    if ($_ -match '^\s*([^#=]+)=(.*)$') { $credentials[$matches[1].Trim()] = $matches[2].Trim().Trim('"').Trim("'") }
}
if (-not $credentials['gitlab_token']) { throw 'Missing gitlab_token in CredentialEnvFile.' }
$headers = @{ 'PRIVATE-TOKEN' = $credentials['gitlab_token'] }
$runnerApi = "https://gitlab.kpkrs.ru/api/v4/runners/$RunnerId"
Invoke-Native $plink @('-batch', '-ssh', '-hostkey', $hostKey, '-i', $privateKey, $server, 'mkdir /srv/v8-ci-gitlab/locks/image-activation.lock')
try {
$runner = Invoke-RestMethod -Headers $headers -Uri $runnerApi
if ($runner.description -ne 'v8-ci-gitlab-dockerman') { throw 'Unexpected GitLab runner identity.' }
$wasPaused = [bool]$runner.paused
$restorePause = $true
$installAttempted = $false
try {
    $deadline = (Get-Date).AddMinutes(10)
    do {
        $pipelines = Invoke-RestMethod -Headers $headers -Uri 'https://gitlab.kpkrs.ru/api/v4/projects/2/pipelines?status=running&per_page=100'
        if (@($pipelines).Count -eq 0) { break }
        if ($wasPaused) { throw 'A managed pipeline is active while runner is paused; resume and finish it before deployment.' }
        if ((Get-Date) -ge $deadline) { throw 'Runner is still busy; deployment was not applied.' }
        Write-Host 'Waiting for active pipelines to finish before pausing runner...'
        Start-Sleep -Seconds 5
    } while ($true)
    $null = Invoke-RestMethod -Headers $headers -Uri $runnerApi -Method Put -ContentType 'application/json' -Body '{"paused":true}'
    $pipelines = Invoke-RestMethod -Headers $headers -Uri 'https://gitlab.kpkrs.ru/api/v4/projects/2/pipelines?status=running&per_page=100'
    if (@($pipelines).Count -ne 0) { throw 'A pipeline started during drain; deployment was not applied. Retry after it finishes.' }
    Write-Host "Uploading Linux musl binary to dockerman (192.168.1.59)..."
    Invoke-Native $pscp @(
        '-batch', '-scp', '-hostkey', $hostKey, '-i', $privateKey,
        $binary, "${server}:$upload"
    )
    $installAttempted = $true
    Invoke-Native $plink @(
        '-batch', '-ssh', '-hostkey', $hostKey, '-i', $privateKey,
        $server, $remoteCommand
    )
} catch {
    if ($installAttempted) { $restorePause = $false }
    throw
} finally {
    & $plink -batch -ssh -hostkey $hostKey -i $privateKey $server "rm -f -- '$upload'"
    if ($LASTEXITCODE -ne 0) { Write-Warning "Could not remove remote upload: $upload" }
    if ($restorePause) {
        $null = Invoke-RestMethod -Headers $headers -Uri $runnerApi -Method Put -ContentType 'application/json' -Body (@{paused=$wasPaused} | ConvertTo-Json)
    } else { Write-Warning 'Installation did not complete successfully; runner remains paused for inspection of the binary and rollback.' }
}
Write-Host "Done: v8-ci $version from $commit is installed on dockerman (192.168.1.59)."
} finally {
    & $plink -batch -ssh -hostkey $hostKey -i $privateKey $server 'rmdir /srv/v8-ci-gitlab/locks/image-activation.lock'
    if ($LASTEXITCODE -ne 0) { Write-Warning 'Could not release deployment lock.' }
}
