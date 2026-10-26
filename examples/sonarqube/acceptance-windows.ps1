[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Desktop','Dockerman')][string]$Target,
    [switch]$PrepareOnly,
    [switch]$Execute
)
$ErrorActionPreference = 'Stop'
if ($PrepareOnly -eq $Execute) { throw 'Choose exactly one of -PrepareOnly or -Execute.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$root = Join-Path $repo ".superpowers/sdd/2026-10-26-sonarqube/windows-$($Target.ToLowerInvariant())"
$checkout = Join-Path $root 'checkout'
$cli = Join-Path $repo 'build/release/windows/v8-ci.exe'
$commit = 'c67d978e2abda1dd7b3ad6d4de8dc2e662b6c37d'
$image = 'sonarsource/sonar-scanner-cli:12.3.0.4285_8.1.0@sha256:47956b669bf486bdad919e1cbd0533223515aa0b6d1d31763e5a3754942df6d7'
$ssh = 'C:\WINDOWS\System32\OpenSSH\ssh.exe'
$sshArgs = @('-F','NUL','-T','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes',
    '-o','IdentitiesOnly=yes','-o','IdentityAgent=none','-o','PreferredAuthentications=publickey',
    '-o','GlobalKnownHostsFile=NUL','-o','UserKnownHostsFile=C:/Users/Oleg/.codex/skills/docker/references/known_hosts',
    '-o','UpdateHostKeys=no','-o','ConnectTimeout=10','-i','C:\Users\Oleg\.ssh\docker\ssh_dockerman')
function Check-Native([string]$Message) { if ($LASTEXITCODE -ne 0) { throw $Message } }
if ($PrepareOnly) {
    if (Test-Path -LiteralPath $root) { throw 'Probe directory already exists; inspect it before reuse.' }
    New-Item -ItemType Directory -Path $root | Out-Null
    & git clone --no-hardlinks --branch develop 'F:/1C/Projects/v8_ci_gitlab' $checkout
    Check-Native 'Acceptance clone failed'
    if ((& git -C $checkout rev-parse HEAD) -ne $commit) { throw 'Unexpected example commit' }
    # Only the disposable fixture loses its excluded credential template.
    Remove-Item -LiteralPath (Join-Path $checkout 'tools/ci/.env.example')
    @{allowed_env=@('SONAR_TOKEN');mount_roots=@($checkout)} | ConvertTo-Json |
        Set-Content -Encoding utf8 (Join-Path $root 'policy.json')
    @{commit=$commit; cli_sha256=(Get-FileHash $cli).Hash; image=$image; target=$Target} |
        ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $root 'manifest.json')
    Get-Content (Join-Path $root 'manifest.json')
    exit 0
}
$manifest = Get-Content -Raw (Join-Path $root 'manifest.json') | ConvertFrom-Json
if ((Get-FileHash $cli).Hash -ne $manifest.cli_sha256) { throw 'Prepared CLI changed' }
if ((& git -C $checkout rev-parse HEAD) -ne $commit) { throw 'Prepared checkout changed' }
$oldToken = [Environment]::GetEnvironmentVariable('SONAR_TOKEN','Process')
$oldBranch = [Environment]::GetEnvironmentVariable('CI_COMMIT_BRANCH','Process')
$oldDocker = [Environment]::GetEnvironmentVariable('V8_CI_DOCKER','Process')
$configPath = Join-Path $checkout 'v8ci.yaml'
$original = [IO.File]::ReadAllText($configPath)
$tunnel = $null
$createdContext = $false
$context = 'desktop-linux'
try {
    # Capture directly into memory: never emit the token or persist it on Windows.
    $secretJson = & $ssh @sshArgs 'root@192.168.1.59' 'cat /srv/v8-ci-gitlab/work/sonar-acceptance-20261026/analysis-token.json'
    Check-Native 'Project token read failed'
    $env:SONAR_TOKEN = ($secretJson | ConvertFrom-Json).token
    if (-not $env:SONAR_TOKEN) { throw 'Project token missing' }
    $secretJson = $null
    $env:CI_COMMIT_BRANCH = 'develop'
    $env:V8_CI_DOCKER = (Get-Command docker.exe -ErrorAction Stop).Source
    if ($Target -eq 'Dockerman') {
        if (Get-NetTCPConnection -LocalPort 23759 -State Listen -ErrorAction SilentlyContinue) { throw 'Tunnel port already occupied' }
        $tunnelArgs = @($sshArgs) + @('-N','-o','ExitOnForwardFailure=yes','-L','127.0.0.1:23759:/var/run/docker.sock','root@192.168.1.59')
        $tunnel = Start-Process -FilePath $ssh -ArgumentList $tunnelArgs -WindowStyle Hidden -PassThru
        $ready = $false
        for ($i=0; $i -lt 50; $i++) {
            if ($tunnel.HasExited) { throw 'SSH tunnel exited' }
            if (Get-NetTCPConnection -LocalPort 23759 -State Listen -ErrorAction SilentlyContinue) { $ready=$true; break }
            Start-Sleep -Milliseconds 200
        }
        if (-not $ready) { throw 'SSH tunnel did not open' }
        $context = 'v8-ci-sonar-acceptance-' + [Guid]::NewGuid().ToString('N')
        & docker context create $context --docker 'host=tcp://127.0.0.1:23759'
        Check-Native 'Ephemeral context create failed'
        $createdContext = $true
    }
    $os = & docker --context $context info --format '{{.OSType}}'
    Check-Native 'Docker info failed'
    if ($os -ne 'linux') { throw 'Linux Docker Engine is required' }
    & docker --context $context pull $image
    Check-Native 'Pinned scanner pull failed'
    $cases = if ($Target -eq 'Desktop') { @('mount','copy') } else { @('auto') }
    foreach ($transport in $cases) {
        [IO.File]::WriteAllText($configPath, $original.Replace('transport: auto', "transport: $transport"))
        $runs = Join-Path $checkout 'build/v8-ci'
        $before = @(Get-ChildItem -LiteralPath $runs -Directory -ErrorAction SilentlyContinue | ForEach-Object Name)
        $log = Join-Path $root "$transport.log"
        & $cli --config $configPath --policy (Join-Path $root 'policy.json') --gui-events `
            run ci-linux --profile file --only-stage sonar.scan --sonar-docker-context $context *> $log
        $code = $LASTEXITCODE
        if ([IO.File]::ReadAllText($log).Contains($env:SONAR_TOKEN)) { throw 'Token found in protected log' }
        if ($code -ne 0) { throw "Analysis failed ($code); inspect $log before further mutations" }
        $fresh = @(Get-ChildItem -LiteralPath $runs -Directory |
            Where-Object { $_.Name -notin $before -and $_.Name -match '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$' })
        if ($fresh.Count -ne 1) { throw 'Expected one fresh run' }
        $run = $fresh[0].FullName
        foreach ($runLog in Get-ChildItem -LiteralPath $run -Recurse -File -Filter '*.log') {
            if ([IO.File]::ReadAllText($runLog.FullName).Contains($env:SONAR_TOKEN)) { throw 'Token found in run log' }
        }
        $result = Get-Content -Raw (Join-Path $run 'results/sonar/sonar.scan/result.json') | ConvertFrom-Json
        $resources = Get-Content -Raw (Join-Path $run 'sonar-resources.json') | ConvertFrom-Json
        if ($result.status -ne 'submitted' -or $resources.cleanup -ne 'clean') { throw 'Submission/cleanup failed' }
        $copied = @($resources.volumes | Where-Object { $_.EndsWith('-source') }).Count -gt 0
        if (($transport -eq 'mount' -and $copied) -or ($transport -ne 'mount' -and -not $copied)) { throw 'Unexpected source transport' }
        $leftContainers = & docker --context $context ps -aq --filter "label=io.v8-ci.sonar.owner=$($resources.nonce)"
        Check-Native 'Container cleanup check failed'
        $leftVolumes = & docker --context $context volume ls -q --filter "label=io.v8-ci.sonar.owner=$($resources.nonce)"
        Check-Native 'Volume cleanup check failed'
        if ($leftContainers -or $leftVolumes) { throw 'Owned resources remain; reconcile before retry' }
        @{case="windows-$Target-$transport";exit=$code;commit=$commit;cli_sha256=$manifest.cli_sha256;run_root=$run;result=$result;
            resources=$resources;source_copy=$copied;token_in_log=$false} | ConvertTo-Json -Depth 20 |
            Set-Content -Encoding utf8 (Join-Path $root "$transport.json")
        Write-Output "PASS windows-$Target-$transport : $($result.status)"
    }
} finally {
    [IO.File]::WriteAllText($configPath,$original)
    [Environment]::SetEnvironmentVariable('SONAR_TOKEN',$oldToken,'Process')
    [Environment]::SetEnvironmentVariable('CI_COMMIT_BRANCH',$oldBranch,'Process')
    [Environment]::SetEnvironmentVariable('V8_CI_DOCKER',$oldDocker,'Process')
    if ($createdContext) { & docker context rm $context | Out-Null }
    if ($tunnel -and -not $tunnel.HasExited) { Stop-Process -Id $tunnel.Id }
}
