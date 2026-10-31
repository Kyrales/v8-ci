$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../guest-session.ps1') -Library
$root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
$outside = "$root-outside"
try {
    $runner = Join-Path $root 'sessions/s-123/runner'
    New-Item -ItemType Directory $runner -Force | Out-Null
    Set-Content (Join-Path $runner 'payload') 'build'
    Set-Content (Join-Path $root 'sessions/s-123/listener.log') 'retained'
    foreach ($query in @({ $null }, { $true }, { throw 'query unavailable' })) {
        if ((Clear-V8CiSessionRunner $root 's-123' $query) -ne 'preserved') { throw 'Unsafe process state accepted' }
        if (!(Test-Path (Join-Path $runner 'payload'))) { throw 'Live work deleted' }
    }
    New-Item -ItemType Directory $outside | Out-Null
    Set-Content (Join-Path $outside 'sentinel') 'external'
    New-Item -ItemType Junction -Path (Join-Path $runner 'escape') -Target $outside | Out-Null
    if ((Clear-V8CiSessionRunner $root 's-123' { $false }) -ne 'preserved') { throw 'Junction accepted' }
    if (!(Test-Path (Join-Path $outside 'sentinel'))) { throw 'External data deleted' }
    [IO.Directory]::Delete((Join-Path $runner 'escape'))
    if ((Clear-V8CiSessionRunner $root '../escape' { $false }) -ne 'preserved') { throw 'Invalid session accepted' }
    $locked = [IO.File]::Open((Join-Path $runner 'payload'), 'Open', 'Read', 'None')
    try {
        if ((Clear-V8CiSessionRunner $root 's-123' { $false }) -ne 'preserved') { throw 'Locked file was not preserved' }
    } finally { $locked.Dispose() }
    (Get-Item -LiteralPath (Join-Path $runner 'payload')).IsReadOnly = $true
    if ((Clear-V8CiSessionRunner $root 's-123' { $false }) -ne 'removed') { throw 'Completed runner not removed' }
    if (Test-Path $runner) { throw 'Runner remains' }
    if (!(Test-Path (Join-Path $root 'sessions/s-123/listener.log'))) { throw 'Listener log lost' }
    'Session cleanup: live/unknown states, junction confinement, completed removal PASS'
} finally {
    # Test-owned roots, with the junction explicitly removed before recursive teardown.
    $link = Join-Path $root 'sessions/s-123/runner/escape'
    if (Test-Path $link) { [IO.Directory]::Delete($link) }
    Remove-Item -LiteralPath $root,$outside -Recurse -Force -ErrorAction SilentlyContinue
}
