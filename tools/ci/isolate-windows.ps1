#requires -Version 7.4
[CmdletBinding()]
param([switch] $DryRun)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'install-windows.ps1') -Library
. (Join-Path $PSScriptRoot 'guest-control.ps1') -Library

function Assert-V8CiPlainPath([string] $Path) {
    $current=[IO.Path]::GetFullPath($Path)
    while ($current) {
        $item=Get-Item -LiteralPath $current -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'reparse-point-in-administrative-path' }
        $parent=[IO.Path]::GetDirectoryName($current)
        if ($parent -eq $current) { break }
        $current=$parent
    }
}

$principal=[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'administrator-required' }

$repositories=@('Kyrales/v8-ci','Kyrales/Merilo_1C')
foreach ($task in Get-ScheduledTask | Where-Object TaskName -like 'V8CiRunnerSession*') {
    if ($task.State -in @('Running','Queued')) { throw 'runner-task-active' }
}
if (@(Get-Process -Name 'Runner.Listener','Runner.Worker' -ErrorAction SilentlyContinue).Count) { throw 'runner-process-active' }
foreach ($path in @('C:/ProgramData/V8CiProjects','C:/ProgramData/V8CiRunner','C:/ProgramData/V8CiArtifacts','C:/ProgramData/V8CiToolchain')) {
    Assert-V8CiPlainPath $path
}
$buildSids=@(Get-LocalUser | Where-Object { $_.Name -in @('ci-build','ci-v8-ci-build','ci-merilo-build') } | ForEach-Object { $_.SID.Value })
foreach ($process in Get-CimInstance Win32_Process) {
    $owner=Invoke-CimMethod -InputObject $process -MethodName GetOwnerSid
    if ($owner.Sid -in $buildSids) { throw 'build-account-processes-remain-drain-before-migration' }
}
if ($DryRun) {
    foreach ($repo in $repositories) { Get-V8CiProjectProfile $repo | ConvertTo-Json -Compress }
    return
}
$controlSid=(Get-LocalUser 'ci-control').SID.Value
$admin=@{'S-1-5-18'='FullControl';'S-1-5-32-544'='FullControl'}
$shared=$admin.Clone(); $shared[$controlSid]='ReadAndExecute'
New-Item -ItemType Directory -Force 'C:/ProgramData/V8CiProjects' | Out-Null
Set-V8CiAcl 'C:/ProgramData/V8CiProjects' $shared
$mapping=@{}
$profiles=@{}
foreach ($repo in $repositories) {
    $profile=Get-V8CiProjectProfile $repo
    $password=[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
    $secure=ConvertTo-SecureString $password -AsPlainText -Force
    if (Get-LocalUser -Name $profile.Account -ErrorAction SilentlyContinue) {
        Set-LocalUser -Name $profile.Account -Password $secure -PasswordNeverExpires $true
    } else {
        New-LocalUser -Name $profile.Account -Password $secure -AccountNeverExpires -PasswordNeverExpires | Out-Null
    }
    Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $profile.Account -ErrorAction SilentlyContinue
    if (@(Get-LocalGroupMember -SID 'S-1-5-32-544' | Where-Object Name -eq "$env:COMPUTERNAME\$($profile.Account)").Count) { throw 'project-account-is-admin' }
    $sid=(Get-LocalUser $profile.Account).SID.Value
    Grant-V8CiBatchLogonRight $sid
    $shared[$sid]='ReadAndExecute'
    $base=$admin.Clone(); $base[$sid]='ReadAndExecute'; $base[$controlSid]='ReadAndExecute'
    Assert-V8CiPlainPath $profile.Root
    New-Item -ItemType Directory -Force $profile.Root | Out-Null
    Set-V8CiAcl $profile.Root $base
    foreach ($name in @('requests','sessions','runtime','keys','home','temp','cache')) {
        $path=Join-Path $profile.Root $name
        Assert-V8CiPlainPath $path
        New-Item -ItemType Directory -Force $path | Out-Null
        $acl=$base.Clone()
        if ($name -in @('sessions','runtime','home','temp','cache')) { $acl[$sid]='Modify' }
        if ($name -eq 'requests') { $acl[$controlSid]='Modify' }
        Set-V8CiAcl $path $acl
    }
    foreach ($name in @('dotnet','cargo','nuget','rustup')) {
        Assert-V8CiPlainPath (Join-Path $profile.Root "cache/$name")
        New-Item -ItemType Directory -Force (Join-Path $profile.Root "cache/$name") | Out-Null
    }
    $rustup=Join-Path $profile.Root 'cache/rustup'
    Assert-V8CiPlainPath (Join-Path $rustup 'settings.toml')
    Copy-Item -LiteralPath 'C:/ProgramData/V8CiToolchain/rustup/settings.toml' -Destination (Join-Path $rustup 'settings.toml') -Force
    if (-not (Test-Path (Join-Path $rustup 'toolchains'))) {
        New-Item -ItemType Junction -Path (Join-Path $rustup 'toolchains') -Target 'C:/ProgramData/V8CiToolchain/rustup/toolchains' | Out-Null
    } elseif ([IO.Path]::GetFullPath([string](Get-Item -LiteralPath (Join-Path $rustup 'toolchains')).Target) -ine [IO.Path]::GetFullPath('C:/ProgramData/V8CiToolchain/rustup/toolchains')) {
        throw 'unexpected-toolchain-junction-target'
    }
    $key=Join-Path $profile.Root 'keys/artifacts'
    Assert-V8CiPlainPath $key
    Assert-V8CiPlainPath ($key+'.pub')
    if (-not (Test-Path $key)) {
        & C:/Windows/System32/OpenSSH/ssh-keygen.exe -q -t ed25519 -N '' -f $key
        if ($LASTEXITCODE) { throw 'project-sftp-key-generation-failed' }
    }
    $privateKeyAcl=$admin.Clone(); $privateKeyAcl[$sid]='Read'
    Set-V8CiAcl $key $privateKeyAcl -File
    Assert-V8CiPlainPath (Join-Path $profile.Root 'keys/known_hosts')
    Copy-Item -LiteralPath 'C:/ProgramData/V8CiArtifacts/known_hosts' -Destination (Join-Path $profile.Root 'keys/known_hosts') -Force
    $sftpUser=if ($repo -ceq 'Kyrales/v8-ci') { 'v8-ci-sftp' } else { 'merilo-sftp' }
    $config=Join-Path $profile.Root 'artifact-config.json'
    Assert-V8CiPlainPath $config
    @{sftp=@{host='192.168.1.145';user=$sftpUser;identity_file=$key;known_hosts=(Join-Path $profile.Root 'keys/known_hosts')}} |
        ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $config -Encoding utf8NoBOM
    Set-V8CiAcl $config $base -File
    $mapping[$sid]=$config
    $profiles[$repo]=@{account=$profile.Account;sid=$sid;public_key=(Get-Content -Raw ($key+'.pub')).Trim()}
    $action=New-ScheduledTaskAction -Execute 'C:/Program Files/PowerShell/7/pwsh.exe' -Argument "-NoProfile -NonInteractive -File C:\ProgramData\V8CiRunner\guest-session.ps1 -Repository $repo"
    $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Register-ScheduledTask -TaskName $profile.Task -Action $action -Settings $settings -User "$env:COMPUTERNAME\$($profile.Account)" -Password $password -RunLevel Limited -Force | Out-Null
    $password=$null; $secure=$null
    $scheduler=New-Object -ComObject 'Schedule.Service'; $scheduler.Connect()
    $scheduler.GetFolder('\').GetTask($profile.Task).SetSecurityDescriptor("D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGX;;;$controlSid)(A;;GR;;;$sid)",0)
}
# Shared code/toolchain must be read-only to both build accounts, including existing children.
foreach ($path in @('C:/ProgramData/V8CiToolchain','C:/ProgramData/V8CiRunner/runner-template')) {
    foreach ($entry in Get-ChildItem -LiteralPath $path -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) {
        # rustup installs these exact executable proxies as relative symlinks.
        # They resolve inside the same protected directory; arbitrary links fail.
        $proxies=@('cargo-clippy.exe','cargo-fmt.exe','cargo-miri.exe','cargo.exe','clippy-driver.exe','rls.exe','rust-analyzer.exe','rust-gdb.exe','rust-gdbgui.exe','rust-lldb.exe','rustc.exe','rustdoc.exe','rustfmt.exe')
        if ($entry.DirectoryName -ine 'C:\ProgramData\V8CiToolchain\cargo\bin' -or $entry.Name -notin $proxies -or $entry.LinkType -ne 'SymbolicLink' -or [string]$entry.Target -cne 'rustup.exe') { throw 'linked-shared-toolchain-entry' }
        Assert-V8CiPlainPath (Join-Path $entry.DirectoryName 'rustup.exe')
    }
    Set-V8CiAcl $path $shared
    $nativePath=[IO.Path]::GetFullPath($path)
    & icacls.exe ($nativePath+'\*') /reset /T /L /Q | Out-Null
    if ($LASTEXITCODE) { throw 'shared-toolchain-acl-reset-failed' }
    Set-V8CiAcl $path $shared
    & icacls.exe $nativePath /setowner '*S-1-5-32-544' /T /L /Q | Out-Null
    if ($LASTEXITCODE) { throw 'shared-toolchain-owner-reset-failed' }
}
Set-V8CiAcl 'C:/ProgramData/V8CiProjects' $shared
foreach ($name in @('guest-control.ps1','guest-session.ps1')) {
    Assert-V8CiPlainPath "C:/ProgramData/V8CiRunner/$name"
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination "C:/ProgramData/V8CiRunner/$name" -Force
    Set-V8CiAcl "C:/ProgramData/V8CiRunner/$name" $shared -File
}
$helperRoot='C:/ProgramData/V8CiArtifacts'
Set-V8CiAcl $helperRoot $shared
foreach ($name in @('artifacts.py','controller.py')) {
    Assert-V8CiPlainPath (Join-Path $helperRoot $name)
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination (Join-Path $helperRoot $name) -Force
    Set-V8CiAcl (Join-Path $helperRoot $name) $shared -File
}
Assert-V8CiPlainPath (Join-Path $helperRoot 'config.json')
@{principals=$mapping} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $helperRoot 'config.json') -Encoding utf8NoBOM
Set-V8CiAcl (Join-Path $helperRoot 'config.json') $shared -File
Set-V8CiAcl (Join-Path $helperRoot 'artifacts') $admin -File
foreach ($name in @('requests','sessions','runtime','keys')) {
    $path="C:/ProgramData/V8CiRunner/$name"
    $acl=$admin.Clone(); $acl[$controlSid]=if ($name -in @('requests','runtime')) { 'Modify' } else { 'ReadAndExecute' }
    Set-V8CiAcl $path $acl
}
if (Get-ScheduledTask -TaskName 'V8CiRunnerSession' -ErrorAction SilentlyContinue) {
    Disable-ScheduledTask -TaskName 'V8CiRunnerSession' | Out-Null
}
# Keep the account/autologin settings intact; its legacy runner task is disabled,
# credentials revoked on homelander and it has no access to either new project tree.
# Only public keys/SIDs are emitted for the homelander migration; no private material.
$profiles | ConvertTo-Json -Depth 5
