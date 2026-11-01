#requires -Version 7.4
[CmdletBinding()]
param(
    [switch] $Library,
    [switch] $ToolchainOnly,
    [switch] $SkipToolchain,
    [string] $ControlPublicKey,
    [string] $ManifestPath = (Join-Path $PSScriptRoot 'windows-tools.example.json')
)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'

function Test-V8CiPackageHash([string] $Path, [string] $Algorithm, [string] $Expected) {
    if ($Algorithm -cnotin @('SHA256','SHA512')) { throw 'unsupported-hash' }
    if ((Get-FileHash -LiteralPath $Path -Algorithm $Algorithm).Hash -ine $Expected) { throw 'package-hash-mismatch' }
    return $true
}

function Set-V8CiAcl([string] $Path, [hashtable] $Access, [switch] $File) {
    $acl = if ($File) { [Security.AccessControl.FileSecurity]::new() } else { [Security.AccessControl.DirectorySecurity]::new() }
    $acl.SetAccessRuleProtection($true,$false)
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    foreach ($sid in $Access.Keys) {
        $inherit = if ($File) { 'None' } else { 'ContainerInherit,ObjectInherit' }
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($sid),$Access[$sid],$inherit,'None','Allow')
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Install-V8CiToolchain([string] $Manifest) {
    $packages = (Get-Content -Raw -LiteralPath $Manifest | ConvertFrom-Json).packages
    $cache='C:\ProgramData\V8CiInstallCache'
    New-Item -ItemType Directory -Path $cache -Force | Out-Null
    Set-V8CiAcl $cache @{'S-1-5-18'='FullControl';'S-1-5-32-544'='FullControl'}
    foreach ($package in $packages) {
        if ($package.file -notmatch '^[A-Za-z0-9._-]+$' -or $package.url -notlike 'https://*') { throw 'invalid-package' }
        $path=Join-Path $cache $package.file
        if (!(Test-Path $path)) { Invoke-WebRequest -Uri $package.url -OutFile $path }
        Test-V8CiPackageHash $path $package.algorithm $package.hash | Out-Null
        if ($package.authenticode -and (Get-AuthenticodeSignature $path).Status -ne 'Valid') { throw 'invalid-package-signature' }
        if ($package.id -eq 'runner') {
            $template='C:\ProgramData\V8CiRunner\runner-template'
            if (Test-Path $template) { throw 'runner-template-already-exists' }
            Expand-Archive -LiteralPath $path -DestinationPath $template
            continue
        }
        $executable=$path
        $arguments = switch ($package.id) {
            'powershell' { $executable='msiexec.exe'; @('/i',"`"$path`"",'/qn','/norestart','ADD_PATH=1') }
            'git' { @('/VERYSILENT','/NORESTART','/ALLUSERS','/SP-') }
            'python' { @('/quiet','InstallAllUsers=1','PrependPath=1','Include_test=0','TargetDir="C:\Program Files\Python314"') }
            'dotnet' { @('/install','/quiet','/norestart') }
            'buildtools' { @('--quiet','--wait','--norestart','--nocache','--installPath','C:\BuildTools',
                '--add','Microsoft.VisualStudio.Workload.VCTools','--includeRecommended') }
            'rustup' {
                $env:RUSTUP_HOME='C:\ProgramData\V8CiToolchain\rustup'
                $env:CARGO_HOME='C:\ProgramData\V8CiToolchain\cargo'
                @('-y','--no-modify-path','--profile','minimal','--default-toolchain','1.98.0')
            }
            default { throw 'unsupported-package' }
        }
        # Native installer arguments contain no credentials.
        $process=Start-Process -FilePath $executable -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
        if ($process.ExitCode -notin @(0,3010)) { throw "installer-failed:$($package.id):$($process.ExitCode)" }
    }
    [Environment]::SetEnvironmentVariable('RUSTUP_HOME','C:\ProgramData\V8CiToolchain\rustup','Machine')
    $path=[Environment]::GetEnvironmentVariable('Path','Machine')
    if ($path -notlike '*V8CiToolchain\cargo\bin*') {
        [Environment]::SetEnvironmentVariable('Path',($path+';C:\ProgramData\V8CiToolchain\cargo\bin'),'Machine')
    }
    $env:Path=[Environment]::GetEnvironmentVariable('Path','Machine')
    $env:CARGO_HOME=$null
}

function Grant-V8CiBatchLogonRight([string] $Sid) {
    $cache='C:\ProgramData\V8CiInstallCache'
    New-Item -ItemType Directory -Path $cache -Force | Out-Null
    Set-V8CiAcl $cache @{'S-1-5-18'='FullControl';'S-1-5-32-544'='FullControl'}
    $prefix=Join-Path $cache ('batch-logon-'+[guid]::NewGuid().ToString('N'))
    & secedit.exe /export /cfg ($prefix+'.before.inf') /areas USER_RIGHTS /quiet | Out-Null
    if ($LASTEXITCODE) { throw 'user-rights-export-failed' }
    $line=Get-Content ($prefix+'.before.inf') | Where-Object { $_ -match '^SeBatchLogonRight\s*=' }
    $existing=if ($line) { @((($line -split '=',2)[1] -split ',').Trim() | Where-Object { $_ }) } else { @() }
    if ($existing -contains ('*'+$Sid)) { return }
    $rights=(@($existing)+('*'+$Sid)) -join ','
    @('[Unicode]','Unicode=yes','[Version]','signature="$CHICAGO$"','Revision=1','[Privilege Rights]',
      ('SeBatchLogonRight = '+$rights)) | Set-Content ($prefix+'.add.inf') -Encoding unicode
    & secedit.exe /configure /db ($prefix+'.sdb') /cfg ($prefix+'.add.inf') /areas USER_RIGHTS /quiet | Out-Null
    if ($LASTEXITCODE) { throw 'batch-logon-right-failed' }
}

if (!$Library) {
    if (!$ToolchainOnly -and (Test-Path 'C:/ProgramData/V8CiProjects')) {
        throw 'Project isolation already provisioned; use isolate-windows.ps1 instead of legacy bootstrap'
    }
    $principal=[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'administrator-required' }
    if (!$ToolchainOnly -and $ControlPublicKey -notmatch '^ssh-ed25519 [A-Za-z0-9+/]{68}( [^\r\n]*)?$') { throw 'ed25519-control-key-required' }
    if (@(Get-Process -Name 'Runner.Listener','Runner.Worker' -ErrorAction SilentlyContinue).Count) { throw 'runner-active' }
    if ((Get-ScheduledTask -TaskName 'V8CiRunnerSession' -ErrorAction SilentlyContinue).State -in @('Running','Queued')) { throw 'task-active' }
    if (!$SkipToolchain) { Install-V8CiToolchain $ManifestPath }
    if ($ToolchainOnly) { return }

    $root='C:\ProgramData\V8CiRunner'
    $buildPlain=[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(36))
    $buildPassword=ConvertTo-SecureString $buildPlain -AsPlainText -Force
    foreach ($name in @('ci-build','ci-control')) {
        $password=if ($name -eq 'ci-build') { $buildPassword } else {
            ConvertTo-SecureString ([Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(36))) -AsPlainText -Force
        }
        if (Get-LocalUser -Name $name -ErrorAction SilentlyContinue) {
            Set-LocalUser -Name $name -Password $password -PasswordNeverExpires $true
        } else {
            New-LocalUser -Name $name -Password $password -AccountNeverExpires -PasswordNeverExpires | Out-Null
        }
        Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $name -ErrorAction SilentlyContinue
        if (@(Get-LocalGroupMember -SID 'S-1-5-32-544' | Where-Object Name -eq "$env:COMPUTERNAME\$name").Count) { throw 'ci-account-is-administrator' }
    }
    $buildSid=(Get-LocalUser 'ci-build').SID.Value
    $controlSid=(Get-LocalUser 'ci-control').SID.Value
    Grant-V8CiBatchLogonRight $buildSid
    $baseAcl=@{'S-1-5-18'='FullControl';'S-1-5-32-544'='FullControl';$buildSid='ReadAndExecute';$controlSid='ReadAndExecute'}
    New-Item -ItemType Directory -Path $root -Force | Out-Null
    Set-V8CiAcl $root $baseAcl
    foreach ($directory in @('requests','sessions','runtime','keys')) {
        $path=Join-Path $root $directory
        New-Item -ItemType Directory -Path $path -Force | Out-Null
        $acl=$baseAcl.Clone()
        if ($directory -eq 'requests') { $acl[$controlSid]='Modify' }
        if ($directory -in @('sessions','runtime')) { $acl[$buildSid]='Modify' }
        if ($directory -eq 'keys') { $acl.Remove($buildSid) }
        Set-V8CiAcl $path $acl
    }
    foreach ($file in @('guest-control.ps1','guest-session.ps1')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination (Join-Path $root $file) -Force
        Set-V8CiAcl (Join-Path $root $file) $baseAcl -File
    }
    $authorized=Join-Path $root 'keys/ci-control'
    $ControlPublicKey | Set-Content -LiteralPath $authorized -Encoding ascii
    Set-V8CiAcl $authorized @{'S-1-5-18'='FullControl';'S-1-5-32-544'='FullControl';$controlSid='Read'} -File
    $pwsh='C:\Program Files\PowerShell\7\pwsh.exe'
    $action=New-ScheduledTaskAction -Execute $pwsh -Argument '-NoProfile -NonInteractive -File C:\ProgramData\V8CiRunner\guest-session.ps1'
    $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Register-ScheduledTask -TaskName 'V8CiRunnerSession' -Action $action -Settings $settings `
        -User "$env:COMPUTERNAME\ci-build" -Password $buildPlain -RunLevel Limited -Force | Out-Null
    $buildPlain=$null
    $scheduler=New-Object -ComObject 'Schedule.Service'; $scheduler.Connect()
    $scheduler.GetFolder('\').GetTask('V8CiRunnerSession').SetSecurityDescriptor(
        "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGX;;;$controlSid)(A;;GR;;;$buildSid)",0)

    Add-WindowsCapability -Online -Name 'OpenSSH.Server~~~~0.0.1.0' | Out-Null
    $sshConfig='C:\ProgramData\ssh\sshd_config'
    if (Test-Path $sshConfig) { Copy-Item $sshConfig ($sshConfig+'.v8ci-before') -Force }
    @'
Port 22
PubkeyAuthentication yes
PasswordAuthentication no
KbdInteractiveAuthentication no
AllowUsers ci-control ci-admin
AllowTcpForwarding no
AllowAgentForwarding no
PermitTunnel no
PermitTTY no
Match User ci-control
    AuthorizedKeysFile C:/ProgramData/V8CiRunner/keys/ci-control
    ForceCommand & "C:/Program Files/PowerShell/7/pwsh.exe" -NoProfile -NonInteractive -File C:/ProgramData/V8CiRunner/guest-control.ps1
Match User ci-admin
    AuthorizedKeysFile C:/ProgramData/ssh/administrators_authorized_keys
'@ | Set-Content -LiteralPath $sshConfig -Encoding ascii
    & "$env:WINDIR\System32\OpenSSH\ssh-keygen.exe" -A
    & "$env:WINDIR\System32\OpenSSH\sshd.exe" -t
    if ($LASTEXITCODE) { throw 'invalid-sshd-config' }
    New-Item -Path 'HKLM:\SOFTWARE\OpenSSH' -Force | Out-Null
    New-ItemProperty -Path 'HKLM:\SOFTWARE\OpenSSH' -Name DefaultShell -Value $pwsh -PropertyType String -Force | Out-Null
    Get-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -ErrorAction SilentlyContinue | Disable-NetFirewallRule | Out-Null
    if (!(Get-NetFirewallRule -Name 'V8Ci-SSH-Control' -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -Name 'V8Ci-SSH-Control' -DisplayName 'V8Ci SSH from homelander' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 22 -RemoteAddress '192.168.1.145' | Out-Null
    }
    Set-Service sshd -StartupType Automatic
    Restart-Service sshd
    'Bootstrap installed. Provision pinned known_hosts, then run isolate-windows.ps1; readiness remains false until both project tasks/toolchains are verified.'
}
