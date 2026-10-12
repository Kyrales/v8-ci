[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $DockerExecutable,
    [Parameter(Mandatory)][string] $DockerContext,
    [Parameter(Mandatory)][string] $IidFile,
    [Parameter(Mandatory)][string] $Reference,
    [Parameter(Mandatory)][string] $Dockerfile,
    [Parameter(Mandatory)][string] $BuildContext,
    [string] $BuildParameters,
    [switch] $NoCache,
    [switch] $PullBase
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'PowerShell 7 required.' }
$env:PUSH_IMAGE = 'false'
$env:DOCKER_SYSTEM_PRUNE = 'false'
$env:DOCKER_CONTEXT = $DockerContext
$arguments = @('--context', $DockerContext, 'build', '--iidfile', $IidFile,
    '--tag', $Reference, '--file', $Dockerfile)
if ($NoCache) { $arguments += '--no-cache' }
if ($PullBase) { $arguments += '--pull' }
if ($BuildParameters) {
    $parameters = Get-Content -LiteralPath $BuildParameters -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
    foreach ($name in $parameters.Keys) { $arguments += @('--build-arg', ($name + '=' + $parameters[$name])) }
}
$arguments += $BuildContext
$start = [System.Diagnostics.ProcessStartInfo]::new($DockerExecutable)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
$child = [System.Diagnostics.Process]::new()
$child.StartInfo = $start
try {
    if (-not $child.Start()) { throw 'Docker client did not start.' }
    $stdout = $child.StandardOutput.BaseStream.CopyToAsync([Console]::OpenStandardOutput())
    $stderr = $child.StandardError.BaseStream.CopyToAsync([Console]::OpenStandardError())
    $child.WaitForExit()
    [void] $stdout.GetAwaiter().GetResult()
    [void] $stderr.GetAwaiter().GetResult()
    $result = $child.ExitCode
}
finally { $child.Dispose() }
exit $result
