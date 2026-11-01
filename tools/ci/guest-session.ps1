param([switch] $Library, [string] $Repository)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Clear-V8CiSessionRunner([string] $Root, [string] $SessionId, [scriptblock] $QueryAlive = {
    $processes = [Diagnostics.Process]::GetProcesses()
    try { return @($processes | Where-Object ProcessName -in @('Runner.Listener','Runner.Worker')).Count -gt 0 }
    finally { foreach ($process in $processes) { $process.Dispose() } }
}) {
    # Called only by the build account after run.cmd returns. Never follow links,
    # use recursive deletion, or infer process exit from build-owned status files.
    try {
        if ($SessionId -cnotmatch '^[a-zA-Z0-9-]{1,80}$') { throw 'invalid-session' }
        $alive = & $QueryAlive
        if ($alive -isnot [bool] -or $alive) { throw 'runner-active-or-unknown' }
        $path = [IO.Path]::GetFullPath($Root)
        foreach ($part in @('', 'sessions', $SessionId, 'runner')) {
            if ($part) { $path = Join-Path $path $part }
            if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'linked-path' }
        }
        $entries = [Collections.Generic.List[IO.FileSystemInfo]]::new()
        $pending = [Collections.Generic.Stack[string]]::new()
        $pending.Push($path)
        while ($pending.Count) {
            $directory = $pending.Pop()
            foreach ($entry in Get-ChildItem -LiteralPath $directory -Force) {
                if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'linked-entry' }
                $entries.Add($entry)
                if ($entry -is [IO.DirectoryInfo]) { $pending.Push($entry.FullName) }
            }
        }
        for ($i = $entries.Count - 1; $i -ge 0; $i--) {
            $entry = $entries[$i]
            $entry.Refresh()
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'linked-entry' }
            if ($entry -is [IO.DirectoryInfo]) { [IO.Directory]::Delete($entry.FullName, $false) }
            else {
                # Git marks pack files read-only. This is our own build account's
                # tree; clear only that attribute, without changing ACLs.
                if ($entry.Attributes -band [IO.FileAttributes]::ReadOnly) {
                    [IO.File]::SetAttributes($entry.FullName, ($entry.Attributes -band (-bnot [IO.FileAttributes]::ReadOnly)))
                }
                [IO.File]::Delete($entry.FullName)
            }
        }
        [IO.Directory]::Delete($path, $false)
        return 'removed'
    } catch {
        Write-Warning ('Runner cleanup preserved leftovers: ' + $_.Exception.Message)
        return 'preserved'
    }
}

if ($Library) { return }
. 'C:\ProgramData\V8CiRunner\guest-control.ps1' -Library
$profile = Get-V8CiProjectProfile $Repository
$expectedSid = (Get-LocalUser -Name $profile.Account).SID.Value
if ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value -cne $expectedSid) { throw 'project-principal-mismatch' }
$root = $profile.Root
$request = Read-V8CiRequest (Get-Content -Raw (Join-Path $root 'requests/current.json'))
if ($request.repository -cne $Repository) { throw 'project-request-mismatch' }
$env:HOME = Join-Path $root 'home'
$env:TEMP = Join-Path $root 'temp'
$env:TMP = $env:TEMP
$env:DOTNET_CLI_HOME = Join-Path $root 'cache/dotnet'
$env:CARGO_HOME = Join-Path $root 'cache/cargo'
$env:RUSTUP_HOME = Join-Path $root 'cache/rustup'
$env:NUGET_PACKAGES = Join-Path $root 'cache/nuget'
$env:GIT_CONFIG_GLOBAL = Join-Path $env:HOME '.gitconfig'
# Project isolation adds a directory level. Local Git remotes used by GUI smoke
# tests need long-path support in every child Git process, including receive-pack.
$env:GIT_CONFIG_COUNT = '1'
$env:GIT_CONFIG_KEY_0 = 'core.longpaths'
$env:GIT_CONFIG_VALUE_0 = 'true'
$env:PATH = 'C:\ProgramData\V8CiToolchain\gh;C:\ProgramData\V8CiToolchain\cargo\bin;' + $env:PATH
$session = Join-Path $root "sessions/$($request.session_id)"
# No reuse or autonomous restart of a previous listener's workdir.
New-Item -ItemType Directory -Path $session -ErrorAction Stop | Out-Null
$runner = Join-Path $session 'runner'
Copy-Item -LiteralPath 'C:\ProgramData\V8CiRunner\runner-template' -Destination $runner -Recurse
Set-Location $runner
try {
    $env:ACTIONS_RUNNER_INPUT_TOKEN = $request.registration_token
    $request.registration_token = $null
    $env:RUNNER_ALLOW_RUNASROOT = $null
    $configurationOutput = & .\config.cmd --unattended --ephemeral --disableupdate `
        --url (Get-V8CiRepositoryUrl $request.repository) --name $request.runner_name `
        --labels 'v8-ci-windows' --work '_work' 2>&1
    $configurationExit = $LASTEXITCODE
    $configurationOutput = $null
    $env:ACTIONS_RUNNER_INPUT_TOKEN = $null
    New-Item -ItemType File -Path (Join-Path $root "runtime/$($request.session_id).consumed") | Out-Null
    if ($configurationExit -ne 0) { exit $configurationExit }
    & .\run.cmd *> (Join-Path $session 'listener.log')
    exit $LASTEXITCODE
} finally {
    $env:ACTIONS_RUNNER_INPUT_TOKEN = $null
    try {
        Set-Location $root
        Clear-V8CiSessionRunner $root $request.session_id *>> (Join-Path $session 'listener.log')
    } catch {
        # Logging/cleanup must never replace the listener's actual exit result.
        Write-Warning 'Runner cleanup/logging failed; inspect the session directory'
    }
}
