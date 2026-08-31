[CmdletBinding()]
param(
    [string]$Version
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = (Resolve-Path (Join-Path $PSScriptRoot '.')).Path
$cargoToml = Join-Path $repo 'Cargo.toml'
$releaseRoot = Join-Path $repo 'build/release'

if (-not $Version) {
    $match = Select-String -Path $cargoToml -Pattern '^version\s*=\s*"([^"]+)"' | Select-Object -First 1
    if (-not $match) { throw 'Could not determine version from Cargo.toml. Pass -Version explicitly.' }
    $Version = $match.Matches[0].Groups[1].Value
}

if ($Version -notmatch '^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$') {
    throw "Invalid version: $Version"
}

function Invoke-Native([string]$File, [string[]]$Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Command failed with exit code ${LASTEXITCODE}: $File $($Arguments -join ' ')" }
}

if (-not (Test-Path -LiteralPath $releaseRoot)) {
    New-Item -ItemType Directory -Path $releaseRoot | Out-Null
}

$windowsDir = Join-Path $releaseRoot 'windows'
$linuxDir = Join-Path $releaseRoot 'linux'
foreach ($currentDir in @($windowsDir, $linuxDir)) {
    if (Test-Path -LiteralPath $currentDir) { Remove-Item -LiteralPath $currentDir -Recurse -Force }
}
New-Item -ItemType Directory -Force -Path $windowsDir, (Join-Path $linuxDir 'gnu'), (Join-Path $linuxDir 'musl') | Out-Null

Write-Host 'Building Windows...'
Invoke-Native 'cargo' @('+1.98.0', 'build', '--locked', '--release', '--target', 'x86_64-pc-windows-msvc')
Copy-Item (Join-Path $repo 'target/x86_64-pc-windows-msvc/release/v8-ci.exe') (Join-Path $windowsDir 'v8-ci.exe')

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { throw 'Docker is required for Linux builds.' }
$mount = "type=bind,source=$repo,target=/workspace"
foreach ($item in @(
    @{ Name = 'gnu'; Target = 'x86_64-unknown-linux-gnu'; Extra = @() },
    @{ Name = 'musl'; Target = 'x86_64-unknown-linux-musl'; Extra = @(
        'apt-get update; apt-get install -y musl-tools curl',
        'curl --proto =https --tlsv1.2 -sSf https://sh.rustup.rs | sh -s -- -y',
        '. /usr/local/cargo/env',
        'rustup target add x86_64-unknown-linux-musl'
    ) }
)) {
    Write-Host "Building Linux $($item.Name)..."
    $commands = @('set -eu') + $item.Extra + @(
        "cargo build --locked --release --target $($item.Target)"
    )
    Invoke-Native 'docker' @('run', '--rm', '--mount', $mount, '--workdir', '/workspace', 'rust:1.98', 'bash', '-c', ($commands -join '; '))
    Copy-Item (Join-Path $repo "target/$($item.Target)/release/v8-ci") (Join-Path $linuxDir "$($item.Name)/v8-ci")
}

foreach ($binary in Get-ChildItem -LiteralPath $releaseRoot -Recurse -File -Filter 'v8-ci*') {
    $hash = (Get-FileHash -LiteralPath $binary.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $($binary.Name)" | Set-Content -LiteralPath "$($binary.FullName).sha256" -Encoding ascii
}

$staging = Join-Path ([IO.Path]::GetTempPath()) ("v8-ci-release-" + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $staging | Out-Null
    Copy-Item (Join-Path $repo 'README.md'), (Join-Path $repo 'CHANGELOG.md'), (Join-Path $repo 'assets'), $windowsDir, $linuxDir -Destination $staging -Recurse
    $archiveVersion = $Version -replace '[^0-9A-Za-z]+', '_'
    $archive = Join-Path $releaseRoot ("v8_ci_v{0}.zip" -f $archiveVersion)
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
    Compress-Archive -Path (Join-Path $staging '*') -DestinationPath $archive -CompressionLevel Optimal
} finally {
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
}

Write-Host "Created: $archive"
