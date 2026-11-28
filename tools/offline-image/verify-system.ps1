[CmdletBinding()]
param([string]$PreparedDirectory)
$ErrorActionPreference='Stop'
$repoRoot=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if(!$PreparedDirectory){$PreparedDirectory=Join-Path $repoRoot 'build/offline-gui-live'}
$inputSet=Get-Content -LiteralPath (Join-Path $PreparedDirectory 'live-result.json') -Raw | ConvertFrom-Json
$context=Join-Path $repoRoot ('build/offline-system-test-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $context | Out-Null
foreach($item in $inputSet.Files | Where-Object Component -ne '01_AstraLinux'){
    $destination=Join-Path $context $item.RelativePath
    New-Item -ItemType Directory -Force (Split-Path $destination -Parent) | Out-Null
    Copy-Item -LiteralPath $item.LocalPath -Destination $destination
}
$recipe=[IO.File]::ReadAllText((Join-Path $repoRoot 'gui/V8Ci.Gui/Assets/Docker/offline-system.Dockerfile.template'))
$recipe=$recipe.Replace('{{BASE_REFERENCE}}',$inputSet.LocalReference).Replace('{{RECIPE_REVISION}}',$inputSet.RecipeRevision).Replace("`r`n","`n")
[IO.File]::WriteAllText((Join-Path $context 'Dockerfile'),$recipe)
$reference='local/v8-ci-offline-system:'+$inputSet.RecipeRevision
& docker build --pull=false --network=none --no-cache --tag $reference $context
if($LASTEXITCODE -ne 0){throw 'Offline system build failed'}
& docker image inspect $reference --format '{{.Id}} {{index .Config.Labels "v8-ci.offline-recipe"}}'
if($LASTEXITCODE -ne 0){throw 'Offline system image is missing'}
Write-Host "Verified system image: $reference"
