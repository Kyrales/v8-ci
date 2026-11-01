[CmdletBinding()]
param([switch] $Library)
$ErrorActionPreference = 'Stop'

function Get-V8CiProjectProfile([string] $Repository) {
    $slug = switch -CaseSensitive ($Repository) {
        'Kyrales/v8-ci' { 'v8-ci' }
        'Kyrales/Merilo_1C' { 'merilo' }
        default { throw 'repository-denied' }
    }
    return @{
        Root = "C:\ProgramData\V8CiProjects\$slug"
        Account = "ci-$slug-build"
        Task = "V8CiRunnerSession-$slug"
        Repository = $Repository
    }
}

function Get-V8CiRepositoryUrl([string] $Repository) {
    switch -CaseSensitive ($Repository) {
        'Kyrales/v8-ci' { return 'https://github.com/Kyrales/v8-ci' }
        'Kyrales/Merilo_1C' { return 'https://github.com/Kyrales/Merilo_1C' }
        default { throw 'repository-denied' }
    }
}


function Read-V8CiRequest([string] $Json) {
    if (!$Json -or $Json.Length -gt 16384) { throw 'invalid-request' }
    $document = [System.Text.Json.JsonDocument]::Parse($Json)
    try {
        if ($document.RootElement.ValueKind -ne 'Object') { throw 'invalid-request' }
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($property in $document.RootElement.EnumerateObject()) {
            if (!$names.Add($property.Name)) { throw 'duplicate-field' }
        }
    } finally { $document.Dispose() }
    $request = ConvertFrom-Json -AsHashtable $Json
    $allowed = switch -CaseSensitive ($request.operation) {
        'status' { @('operation') }
        'start-session' { @('operation','session_id','repository','runner_name','labels','registration_token') }
        default { throw 'unsupported-operation' }
    }
    if ($request.Count -ne $allowed.Count) { throw 'invalid-fields' }
    foreach ($name in $request.Keys) {
        if ($allowed -cnotcontains $name) { throw 'invalid-fields' }
    }
    if ($request.operation -ceq 'start-session') {
        if ($request.repository -cnotin @('Kyrales/v8-ci','Kyrales/Merilo_1C')) { throw 'repository-denied' }
        if ($request.session_id -isnot [string] -or $request.session_id -cnotmatch '^[a-zA-Z0-9-]{1,80}$') { throw 'invalid-session' }
        if ($request.runner_name -isnot [string] -or $request.runner_name -cnotmatch '^v8-ci-win-[a-zA-Z0-9-]{1,80}$') { throw 'invalid-runner-name' }
        if ($request.labels -isnot [array] -or $request.labels.Count -ne 1 -or $request.labels[0] -cne 'v8-ci-windows') { throw 'labels-denied' }
        if ($request.registration_token -isnot [string] -or $request.registration_token -cnotmatch '^[A-Za-z0-9_\-.]{1,2048}$') { throw 'invalid-token' }
    }
    return $request
}

function Get-V8CiStartDecision($Request, $CurrentSession, $ListenerAlive, [bool] $Ready) {
    if (!$Ready) { throw 'guest-not-ready' }
    if ($null -eq $ListenerAlive) { throw 'listener-state-unknown' }
    if ($CurrentSession -ceq $Request.session_id) {
        if ($ListenerAlive) { return 'already-active' }
        return 'already-finished'
    }
    if ($ListenerAlive) { throw 'session-active' }
    return 'start'
}

function Get-V8CiListenerState([string] $TaskState, [int] $ProcessCount, [bool] $ProcessQueryOk) {
    if ($ProcessCount -gt 0 -or $TaskState -eq 'Running') { return $true }
    if (!$ProcessQueryOk -or $TaskState -ne 'Ready') { return $null }
    return $false
}

function Get-V8CiGuestStatus {
    $scheduler = New-Object -ComObject 'Schedule.Service'
    $scheduler.Connect()
    $current = $null
    if (Test-Path $script:RequestPath) { $current = Get-Content -Raw $script:RequestPath | ConvertFrom-Json -AsHashtable }
    $repository = if ($current) { $current.repository } else { 'Kyrales/v8-ci' }
    $profile = Get-V8CiProjectProfile $repository
    $task = $scheduler.GetFolder('\').GetTask($profile.Task)
    foreach ($otherRepository in @('Kyrales/v8-ci','Kyrales/Merilo_1C')) {
        $other = Get-V8CiProjectProfile $otherRepository
        $otherTask = $scheduler.GetFolder('\').GetTask($other.Task)
        if ($other.Task -ne $profile.Task -and [int]$otherTask.State -ne 3) { throw 'other-project-task-not-idle' }
    }
    $taskState = switch ([int]$task.State) { 3 { 'Ready' } 4 { 'Running' } default { 'Unknown' } }
    $queryOk = $true
    $processCount = 0
    try {
        $processCount = @([Diagnostics.Process]::GetProcesses() | Where-Object ProcessName -in @('Runner.Listener','Runner.Worker')).Count
    } catch { $queryOk = $false }
    $alive = Get-V8CiListenerState $taskState $processCount $queryOk
    # A build-owned file may request secret removal, never prove listener exit.
    if ($current -and $current.registration_token -and
        (Test-Path (Join-Path $profile.Root "runtime/$($current.session_id).consumed"))) {
        $current.registration_token = $null
        Write-V8CiCurrentRequest $current
    }
    $toolchain = Test-Path (Join-Path $script:Root 'toolchain-verified.json')
    [ordered]@{
        boot_id=('{0}:{1}' -f $env:COMPUTERNAME,(Get-ItemPropertyValue -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters' -Name BootId -ErrorAction Stop))
        ready=($toolchain -and $null -ne $alive)
        session_id=$(if ($current) { $current.session_id } else { $null })
        listener_alive=$alive
        listener_exit=$(if ($alive -ceq $false) { [long]$task.LastTaskResult } else { $null })
        accepted_job_id=$null; toolchain_ok=$toolchain
    }
}

function Write-V8CiCurrentRequest($Request) {
    $temporary = $script:RequestPath + '.tmp'
    $Request | ConvertTo-Json -Compress | Set-Content -LiteralPath $temporary -Encoding utf8NoBOM
    Move-Item -LiteralPath $temporary -Destination $script:RequestPath -Force
    $profile = Get-V8CiProjectProfile $Request.repository
    $projectRequest = Join-Path $profile.Root 'requests/current.json'
    $Request | ConvertTo-Json -Compress | Set-Content -LiteralPath ($projectRequest+'.tmp') -Encoding utf8NoBOM
    Move-Item -LiteralPath ($projectRequest+'.tmp') -Destination $projectRequest -Force
}

if (!$Library) {
    $lock = $null
    try {
        $request = Read-V8CiRequest ([Console]::In.ReadToEnd())
        $script:Root = 'C:\ProgramData\V8CiRunner'
        $script:RequestPath = Join-Path $script:Root 'requests/current.json'
        $lock = [IO.File]::Open((Join-Path $script:Root 'requests/control.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
        $status = Get-V8CiGuestStatus
        if ($request.operation -ceq 'start-session') {
            $decision = Get-V8CiStartDecision $request $status.session_id $status.listener_alive $status.ready
            if ($decision -eq 'start') {
                Write-V8CiCurrentRequest $request
                $scheduler = New-Object -ComObject 'Schedule.Service'
                $scheduler.Connect()
                $profile = Get-V8CiProjectProfile $request.repository
                $scheduler.GetFolder('\').GetTask($profile.Task).Run($null) | Out-Null
            }
            $status['result']=$decision
            $status['session_id']=$request.session_id
            # Task startup is asynchronous; do not report a stopped listener.
            if ($decision -eq 'start') { $status['listener_alive']=$null; $status['listener_exit']=$null }
        }
        $status | ConvertTo-Json -Compress
    } catch {
        # Never serialize the input, native command, exception message or token.
        [Console]::Out.WriteLine('{"error":"guest-control-failed","ready":false,"listener_alive":null}')
        exit 1
    } finally { if ($lock) { $lock.Dispose() } }
}
