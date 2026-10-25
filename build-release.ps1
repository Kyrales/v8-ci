[CmdletBinding()]
param(
    [string]$Version,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = (Resolve-Path (Join-Path $PSScriptRoot '.')).Path
$cargoToml = Join-Path $repo 'Cargo.toml'
$releaseRoot = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory, $repo) } else { Join-Path $repo 'build/release' }
if ($OutputDirectory -and (Test-Path -LiteralPath $releaseRoot)) {
    if (-not (Test-Path -LiteralPath $releaseRoot -PathType Container) -or
        @(Get-ChildItem -LiteralPath $releaseRoot -Force).Count -ne 0) {
        throw 'OutputDirectory must be an empty directory; existing files will not be removed.'
    }
}

if (-not $Version) {
    $match = Select-String -Path $cargoToml -Pattern '^version\s*=\s*"([^"]+)"' | Select-Object -First 1
    if (-not $match) { throw 'Could not determine version from Cargo.toml. Pass -Version explicitly.' }
    $Version = $match.Matches[0].Groups[1].Value
}

if ($Version -notmatch '^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$') {
    throw "Invalid version: $Version"
}
$packageVersion = [regex]::Match([IO.File]::ReadAllText($cargoToml), '(?ms)^\[package\]\s*\r?\n(?:(?!^\[).)*?^version\s*=\s*"([^"]+)"').Groups[1].Value
if ($Version -ne $packageVersion) { throw 'Release version must match Cargo.toml [package].version.' }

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
    $resolved = [IO.Path]::GetFullPath($currentDir)
    if (-not $resolved.StartsWith([IO.Path]::GetFullPath($releaseRoot).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe release cleanup path.' }
    if (Test-Path -LiteralPath $currentDir) { Remove-Item -LiteralPath $currentDir -Recurse -Force }
}
New-Item -ItemType Directory -Force -Path $windowsDir, (Join-Path $linuxDir 'gnu'), (Join-Path $linuxDir 'musl') | Out-Null

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { throw 'Docker is required for Linux builds.' }
$mount = "type=bind,source=$repo,target=/workspace"
$cargoRegistry = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.cargo/registry'
$cargoCacheArguments = @()
if (Test-Path -LiteralPath $cargoRegistry -PathType Container) {
    $cargoCacheArguments = @('--mount', "type=bind,source=$cargoRegistry,target=/usr/local/cargo/registry")
}
$muslBuilderImage = 'v8-ci-build-musl:rust-1.98'
Write-Host 'Checking cached Linux musl build tools...'
Invoke-Native 'docker' @('build', '--pull', '--tag', $muslBuilderImage, (Join-Path $repo 'tools/release-linux'))
foreach ($item in @(
    @{ Name = 'gnu'; Target = 'x86_64-unknown-linux-gnu'; Image = $muslBuilderImage },
    @{ Name = 'musl'; Target = 'x86_64-unknown-linux-musl'; Image = $muslBuilderImage }
)) {
    Write-Host "Building Linux $($item.Name)..."
    Invoke-Native 'docker' (@('run', '--rm', '--mount', $mount) + $cargoCacheArguments + @('--workdir', '/workspace', $item.Image, 'bash', '-c', "set -eu; cargo build --locked --release --target $($item.Target)"))
    Copy-Item (Join-Path $repo "target/$($item.Target)/release/v8-ci") (Join-Path $linuxDir "$($item.Name)/v8-ci")
}

Write-Host 'Building Windows...'
& (Join-Path $repo 'tools/publish-gui.ps1') -OutputDirectory $windowsDir -CiImageRuntimePath (Join-Path $linuxDir 'musl/v8-ci')

foreach ($binary in Get-ChildItem -LiteralPath $releaseRoot -Recurse -File -Filter 'v8-ci*') {
    $hash = (Get-FileHash -LiteralPath $binary.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $($binary.Name)" | Set-Content -LiteralPath "$($binary.FullName).sha256" -Encoding ascii
}

$staging = Join-Path ([IO.Path]::GetTempPath()) ("v8-ci-package-" + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $staging | Out-Null
    Copy-Item (Join-Path $repo 'README.md'), (Join-Path $repo 'CHANGELOG.md'), (Join-Path $repo 'assets'), $windowsDir, $linuxDir -Destination $staging -Recurse
    $archiveVersion = $Version -replace '[^0-9A-Za-z]+', '_'
    $archive = Join-Path $releaseRoot ("v8_ci_v{0}.zip" -f $archiveVersion)
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
    Compress-Archive -Path (Join-Path $staging '*') -DestinationPath $archive -CompressionLevel Optimal
} finally {
    $resolvedStaging = [IO.Path]::GetFullPath($staging)
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    if (-not $resolvedStaging.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetFileName($resolvedStaging) -notmatch '^v8-ci-package-[0-9a-f]{32}$') { throw 'Unsafe package cleanup path.' }
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
}

Write-Host "Created: $archive"
