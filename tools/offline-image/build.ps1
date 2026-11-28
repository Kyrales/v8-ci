[CmdletBinding()]
param([string]$OutputDirectory,[switch]$SkipPrepare)
$ErrorActionPreference='Stop'
$repoRoot=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if(!$OutputDirectory){$OutputDirectory=Join-Path $repoRoot 'build/offline-image'}
$output=[IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Force -Path $output | Out-Null
$baseImage=[regex]::Match([IO.File]::ReadAllText((Join-Path $repoRoot 'gui/V8Ci.Gui/Docker/DockerBuildSettings.cs')),'DefaultBaseImage = "([^"]+)"').Groups[1].Value
if(!$baseImage){throw 'Base image reference is missing'}
$headers=@{'User-Agent'='v8-ci-offline-preparer'}
$scrotSource='https://api.github.com/repos/resurrecting-open-source-projects/scrot/tarball/7a169bc19d5a63707ea73d88210e7e8b72a1cd08'
if(!$SkipPrepare){
    Invoke-WebRequest $scrotSource -Headers $headers -OutFile (Join-Path $output 'scrot-source.tar.gz')
    & docker run --rm --mount "type=bind,source=$PSScriptRoot,target=/tools,readonly" --mount "type=bind,source=$output,target=/out" --entrypoint /bin/bash $baseImage /tools/prepare-components.sh
    if($LASTEXITCODE -ne 0){throw 'Component preparation failed'}
}
function Artifact([string]$name,[string]$source,[string]$file){
    $item=Get-Item -LiteralPath $file
    return [ordered]@{Name=$name;Source=$source;Sha256=(Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant();Bytes=$item.Length}
}
$groups=[ordered]@{}
$registry=$baseImage.Split('/')[0];$repository=$baseImage.Substring($registry.Length+1).Split('@')[0];$digest=$baseImage.Split('@')[1]
$manifestUrl="https://$registry/v2/$repository/manifests/$digest"
$challenge=(Invoke-WebRequest $manifestUrl -SkipHttpErrorCheck).Headers['WWW-Authenticate'] -join ''
$fields=@{};foreach($match in [regex]::Matches($challenge,'([a-z]+)="([^"]*)"')){$fields[$match.Groups[1].Value]=$match.Groups[2].Value}
if($fields.Count){
    $token=Invoke-RestMethod ($fields.realm+'?service='+[Uri]::EscapeDataString($fields.service)+'&scope='+[Uri]::EscapeDataString($fields.scope))
    $headers.Authorization='Bearer '+$token.token
}
$baseDirectory=Join-Path $output '01_AstraLinux';New-Item -ItemType Directory -Force $baseDirectory | Out-Null
$manifestFile=Join-Path $baseDirectory 'manifest.json'
Invoke-WebRequest $manifestUrl -Headers $headers -OutFile $manifestFile
if('sha256:'+(Get-FileHash $manifestFile).Hash.ToLowerInvariant() -ne $digest){throw 'Base manifest digest mismatch'}
$manifest=Get-Content $manifestFile -Raw | ConvertFrom-Json
$baseArtifacts=@((Artifact 'manifest.json' $manifestUrl $manifestFile))
$baseArtifacts+= [ordered]@{Name='config.json';Source="https://$registry/v2/$repository/blobs/$($manifest.config.digest)";Sha256=$manifest.config.digest.Substring(7);Bytes=$manifest.config.size}
for($i=0;$i -lt $manifest.layers.Count;$i++){
    $layer=$manifest.layers[$i]
    $baseArtifacts+= [ordered]@{Name=('layer-{0:D2}.tar.gz' -f $i);Source="https://$registry/v2/$repository/blobs/$($layer.digest)";Sha256=$layer.digest.Substring(7);Bytes=$layer.size}
}
$groups['01_AstraLinux']=$baseArtifacts
$packages=@();foreach($line in Get-Content (Join-Path $output 'package-uris.txt')){
    if($line -match "^'([^']+)' ([^ ]+) ([0-9]+) "){
        $source=$Matches[1];$name=$Matches[2]
        $packages+=Artifact $name $source (Join-Path $output "02_SystemPackages/$name")
    }
}
if($packages.Count -lt 20){throw 'Incomplete package catalog'}
$groups['02_SystemPackages']=$packages
$assetDirectory=Join-Path $repoRoot 'gui/V8Ci.Gui/Assets/Offline';New-Item -ItemType Directory -Force $assetDirectory | Out-Null
& docker run --rm --network=none --mount "type=bind,source=$PSScriptRoot,target=/tools,readonly" --mount "type=bind,source=$output/02_SystemPackages,target=/packages" --entrypoint /bin/bash $baseImage /tools/package-index.sh
if($LASTEXITCODE -ne 0){throw 'Package index preparation failed'}
$packageIndex=Join-Path $output '02_SystemPackages/Packages.gz'
Copy-Item -LiteralPath $packageIndex -Destination (Join-Path $assetDirectory 'Packages.gz')
$groups['02_SystemPackages']+=Artifact 'Packages.gz' 'embedded:V8Ci.Gui.Offline.Packages.gz' $packageIndex
$scrot=Join-Path $output '03_Scrot/scrot-linux-x64.tar.gz'
Copy-Item -LiteralPath $scrot -Destination (Join-Path $assetDirectory 'scrot-linux-x64.tar.gz')
$groups['03_Scrot']=@((Artifact 'scrot-linux-x64.tar.gz' 'embedded:V8Ci.Gui.Offline.scrot-linux-x64.tar.gz' $scrot))
# Pin the independent public mirror and verify every original installer against Winetricks' published hashes.
$fontCommit=(Invoke-RestMethod 'https://api.github.com/repos/pushcx/corefonts/commits/master' -Headers @{'User-Agent'='v8-ci-offline-preparer'}).sha
$winetricksCommit=(Invoke-RestMethod 'https://api.github.com/repos/Winetricks/winetricks/commits/master' -Headers @{'User-Agent'='v8-ci-offline-preparer'}).sha
$winetricks=(Invoke-WebRequest "https://raw.githubusercontent.com/Winetricks/winetricks/$winetricksCommit/src/winetricks").Content
$fonts=@();$fontsDirectory=Join-Path $output '04_Fonts';New-Item -ItemType Directory -Force $fontsDirectory | Out-Null
foreach($line in ($winetricks -split "`n")){
    if($line -match 'w_download_to corefonts "[^"\r\n]*/([^/"\r\n]+\.exe)" ([a-f0-9]{64})'){
        $name=$Matches[1];$expected=$Matches[2];$source="https://raw.githubusercontent.com/pushcx/corefonts/$fontCommit/$name"
        $file=Join-Path $fontsDirectory $name
        Invoke-WebRequest $source -OutFile $file
        if((Get-FileHash $file).Hash.ToLowerInvariant() -ne $expected){throw "Font digest mismatch: $name"}
        $fonts+=Artifact $name $source $file
    }
}
if($fonts.Count -ne 11){throw 'Incomplete corefonts catalog'}
$groups['04_Fonts']=$fonts
$catalog=[ordered]@{SchemaVersion=1;Revision='astra-1.8.6-scrot-1.12.1';BaseReference=$baseImage;BaseManifestDigest=$digest;BaseMediaType=$manifest.mediaType;FontChecksumSource="https://github.com/Winetricks/winetricks/blob/$winetricksCommit/src/winetricks";Components=$groups}
$json=$catalog | ConvertTo-Json -Depth 10
[IO.File]::WriteAllText((Join-Path $assetDirectory 'catalog.json'),$json)
[IO.File]::WriteAllText((Join-Path $output 'catalog.json'),$json)
Write-Host "Prepared $($packages.Count) packages, scrot and $($fonts.Count) font installers: $output"
