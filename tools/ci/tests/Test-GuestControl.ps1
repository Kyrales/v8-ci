$ErrorActionPreference = 'Stop'
$control = Join-Path $PSScriptRoot '../guest-control.ps1'
if (!(Test-Path $control)) { throw 'Guest dispatcher has not been implemented' }
. $control -Library

function Assert-Throws([scriptblock] $Action) {
    $caught = $false
    try { & $Action | Out-Null } catch { $caught = $true }
    if (!$caught) { throw 'Unsafe request was accepted' }
}
function Assert-Equal($Actual, $Expected) {
    if ($Actual -cne $Expected) { throw "Expected [$Expected], got [$Actual]" }
}
$valid = @{
    operation='start-session'; session_id='s-123'; repository='Kyrales/v8-ci'
    runner_name='v8-ci-win-s-123'; labels=@('v8-ci-windows')
    registration_token='DO-NOT-LOG-THIS-TOKEN'
}
foreach ($operation in @('exec','shutdown','start-session;whoami','')) {
    Assert-Throws { Read-V8CiRequest (@{operation=$operation} | ConvertTo-Json -Compress) }
}
Assert-Throws { Read-V8CiRequest '{"operation":"status","path":"C:\\Windows"}' }
Assert-Throws { Read-V8CiRequest '{"operation":"status","operation":"start-session"}' }
foreach ($change in @(
    @{repository='other/repo'}, @{session_id='../escape'}, @{runner_name='bad name'},
    @{labels=@('arbitrary-label')}, @{registration_token="bad`nvalue"}, @{path='C:\other'}
)) {
    $request = $valid.Clone()
    foreach ($key in $change.Keys) { $request[$key]=$change[$key] }
    Assert-Throws { Read-V8CiRequest ($request | ConvertTo-Json -Compress) }
}
$request = Read-V8CiRequest ($valid | ConvertTo-Json -Compress)
Assert-Equal $request.repository 'Kyrales/v8-ci'
Assert-Equal (Get-V8CiStartDecision $request $null $false $true) 'start'
Assert-Equal (Get-V8CiStartDecision $request 's-123' $true $true) 'already-active'
Assert-Equal (Get-V8CiStartDecision $request 's-123' $false $true) 'already-finished'
Assert-Throws { Get-V8CiStartDecision $request 'other' $true $true }
Assert-Throws { Get-V8CiStartDecision $request $null $null $true }
Assert-Throws { Get-V8CiStartDecision $request $null $false $false }
Assert-Equal (Get-V8CiListenerState 'Ready' 0 $true) $false
Assert-Equal (Get-V8CiListenerState 'Ready' 1 $true) $true
Assert-Equal (Get-V8CiListenerState 'Running' 0 $true) $true
Assert-Equal (Get-V8CiListenerState 'Ready' 0 $false) $null
Assert-Equal (Get-V8CiListenerState 'Queued' 0 $true) $null

# Real CLI errors must never echo attacker-supplied tokens, even on invalid input.
$bad = $valid.Clone(); $bad.repository='other/repo'
$output = ($bad | ConvertTo-Json -Compress) | & pwsh -NoProfile -File $control 2>&1
if ($LASTEXITCODE -eq 0) { throw 'CLI accepted foreign repository' }
if (($output | Out-String).Contains($valid.registration_token)) { throw 'Secret leaked to CLI output' }
'Guest control: request isolation, duplicate sessions, unknown state and redaction PASS'

$installer = Join-Path $PSScriptRoot '../install-windows.ps1'
if (!(Test-Path $installer)) { throw 'Windows installer has not been implemented' }
. $installer -Library
$temporary = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString()+'.txt')
try {
    [IO.File]::WriteAllText($temporary,'verified installer bytes')
    $hash=(Get-FileHash $temporary -Algorithm SHA256).Hash
    Assert-Equal (Test-V8CiPackageHash $temporary 'SHA256' $hash) $true
    Assert-Throws { Test-V8CiPackageHash $temporary 'SHA256' ('0'*64) }
    Assert-Throws { Test-V8CiPackageHash $temporary 'MD5' ('0'*32) }
    [IO.File]::AppendAllText($temporary,'tampered')
    Assert-Throws { Test-V8CiPackageHash $temporary 'SHA256' $hash }
} finally { Remove-Item -LiteralPath $temporary -Force }
'Windows installer: altered packages rejected PASS'

$sample = $valid.Clone(); $sample.repository='Kyrales/Sample_1C'
$sampleRequest = Read-V8CiRequest ($sample | ConvertTo-Json -Compress)
Assert-Equal $sampleRequest.repository 'Kyrales/Sample_1C'
Assert-Equal (Get-V8CiRepositoryUrl $sampleRequest.repository) 'https://github.com/Kyrales/Sample_1C'
Assert-Equal (Get-V8CiRepositoryUrl $valid.repository) 'https://github.com/Kyrales/v8-ci'
foreach ($repository in @('https://github.com/Kyrales/v8-ci','Kyrales/other','kyrales/v8-ci','Kyrales/Sample_1C/../other')) {
    Assert-Throws { Get-V8CiRepositoryUrl $repository }
}
Assert-Throws { Get-V8CiStartDecision $sampleRequest 's-existing' $true $true }
'Shared repositories: exact allowlist, registration URL and one listener PASS'
