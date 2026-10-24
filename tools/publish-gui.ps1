[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory, [string]$CiImageRuntimePath)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not $CiImageRuntimePath) { $CiImageRuntimePath = Join-Path $repo 'build/release/linux/musl/v8-ci' }
$CiImageRuntimePath = [IO.Path]::GetFullPath($CiImageRuntimePath)
if (-not (Test-Path -LiteralPath $CiImageRuntimePath -PathType Leaf)) { throw 'Build Linux musl v8-ci first with build-release.ps1.' }
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) {
    if (-not (Test-Path -LiteralPath $output -PathType Container)) { throw 'OutputDirectory must be a directory.' }
    if (@(Get-ChildItem -LiteralPath $output -Force).Count -ne 0) { throw 'OutputDirectory must be empty; existing files will not be overwritten.' }
}
$cargo = [IO.File]::ReadAllText((Join-Path $repo 'Cargo.toml'))
$version = [regex]::Match($cargo, '(?ms)^\[package\]\s*\r?\n(?:(?!^\[).)*?^version\s*=\s*"([^"]+)"').Groups[1].Value
if (-not $version) { throw 'Cargo package version is missing.' }
function Invoke-Checked([string]$File, [string[]]$Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File failed with exit code $LASTEXITCODE" }
}
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$stage = Join-Path $tempRoot ('v8-ci-gui-publish-' + [guid]::NewGuid().ToString('N'))
Push-Location $repo
try {
    Invoke-Checked 'dotnet' @('restore', 'gui/V8Ci.Gui/V8Ci.Gui.csproj', '--locked-mode')
    Invoke-Checked 'dotnet' @('publish', 'gui/V8Ci.Gui/V8Ci.Gui.csproj', '-c', 'Release', '--no-restore', '-o', $stage, '-p:DebugType=None', '-p:DebugSymbols=false', "-p:CiImageRuntimePath=$CiImageRuntimePath")
    Invoke-Checked 'cargo' @('+1.98.0', 'build', '--locked', '--release', '--target', 'x86_64-pc-windows-msvc')
    $gui = Join-Path $stage 'v8-ci_gui.exe'
    $cli = Join-Path $repo 'target/x86_64-pc-windows-msvc/release/v8-ci.exe'
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($gui).ProductVersion -ne $version) { throw 'Published GUI version differs from Cargo.toml.' }
    $cliVersion = & $cli --version
    if ($LASTEXITCODE -ne 0 -or "$cliVersion".Trim() -ne "v8-ci $version") { throw 'Published CLI version differs from Cargo.toml.' }
    New-Item -ItemType Directory -Force -Path $output | Out-Null
    Copy-Item -LiteralPath $gui -Destination (Join-Path $output 'v8-ci_gui.exe')
    Copy-Item -LiteralPath $cli -Destination (Join-Path $output 'v8-ci.exe')
    $manifest = [ordered]@{ version = $version; runtime = 'win-x64'; selfContained = $true; gui = 'v8-ci_gui.exe'; cli = 'v8-ci.exe' }
    $manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'manifest.json') -Encoding utf8
    $sums = foreach ($name in @('v8-ci_gui.exe', 'v8-ci.exe', 'manifest.json')) {
        $hash = (Get-FileHash -LiteralPath (Join-Path $output $name) -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $name"
    }
    $sums | Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS') -Encoding ascii
    Write-Host "Published v8-ci ${version}: $output"
} finally {
    Pop-Location
    $resolvedStage = [IO.Path]::GetFullPath($stage)
    if (-not $resolvedStage.StartsWith($tempRoot.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolvedStage) -notmatch '^v8-ci-gui-publish-[0-9a-f]{32}$') { throw 'Unsafe staging cleanup path.' }
    if (Test-Path -LiteralPath $resolvedStage) { Remove-Item -LiteralPath $resolvedStage -Recurse -Force }
}
