[CmdletBinding()]
param([switch]$PrepareOnly, [switch]$Execute, [switch]$Resume)
$ErrorActionPreference = 'Stop'
if ($PrepareOnly -eq $Execute) { throw 'Choose PrepareOnly or Execute' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$example = 'F:\1C\Projects\v8_ci_gitlab'
$root = Join-Path $repo '.superpowers/sdd/2026-10-26-sonarqube/gitlab-acceptance'
$branch = 'codex/sonar-acceptance-0.1.19'
$expectedLocal = 'c67d978e2abda1dd7b3ad6d4de8dc2e662b6c37d'
$expectedRemote = 'd0a3a2c67ed639c84c7b34d8e130843134e1f831'
$credentialValues = @{}
Get-Content (Join-Path $example '.env') | ForEach-Object {
    if ($_ -match '^\s*([^#=]+)=(.*)$') { $credentialValues[$matches[1].Trim()]=$matches[2].Trim().Trim('"').Trim("'") }
}
if (-not $credentialValues['gitlab_token']) { throw 'GitLab credential missing' }
$headers = @{'PRIVATE-TOKEN'=$credentialValues['gitlab_token']}
function Api([string]$Method, [string]$Path, $Body=$null) {
    $args = @{Method=$Method; Uri="https://gitlab.kpkrs.ru/api/v4/$Path"; Headers=$headers}
    if ($null -ne $Body) { $args.ContentType='application/json'; $args.Body=($Body | ConvertTo-Json -Depth 20 -Compress) }
    try { $apiResult = Invoke-RestMethod @args; return $apiResult } catch { throw "GitLab $Method $Path failed (HTTP $([int]$_.Exception.Response.StatusCode))" }
}
$ssh = (Get-Command ssh.exe -ErrorAction Stop).Source
$sshArgs = @('-F','NUL','-T','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes',
    '-o','IdentitiesOnly=yes','-o','IdentityAgent=none','-o','PreferredAuthentications=publickey',
    '-o','GlobalKnownHostsFile=NUL','-o','UserKnownHostsFile=C:/Users/Oleg/.codex/skills/docker/references/known_hosts',
    '-o','UpdateHostKeys=no','-o','ConnectTimeout=10','-i','C:\Users\Oleg\.ssh\docker\ssh_dockerman','root@192.168.1.59')
function Registry { Get-Content 'C:\Users\Oleg\.codex\skills\docker\references\servers.md' | Out-String | Out-Null }
function NativeCheck { if ($LASTEXITCODE -ne 0) { throw "Native command failed ($LASTEXITCODE)" } }
function Save($Value, [string]$Name) { $Value | ConvertTo-Json -Depth 30 | Set-Content -Encoding utf8 (Join-Path $root $Name) }
if ((& git -C $example rev-parse HEAD).Trim() -ne $expectedLocal) { throw 'Local example changed; review before executing' }
NativeCheck
if (& git -C $example status --porcelain) { throw 'Example checkout is dirty' }
$remote = Api GET 'projects/2/repository/branches/develop'
if ($remote.commit.id -ne $(if ($Resume) {$expectedLocal} else {$expectedRemote})) { throw 'Remote develop changed; review before executing' }
$runner = Api GET 'runners/1'
if ($runner.description -ne 'v8-ci-gitlab-dockerman' -or $runner.status -ne 'online') { throw 'Runner identity/status changed' }
$running = @(Api GET 'runners/1/jobs?status=running&per_page=100')
if ($running.Count) { throw 'Runner has active jobs; retry after they finish' }
$variables = @(Api GET 'projects/2/variables?per_page=100')
if (-not $Resume -and ($variables | Where-Object key -EQ SONAR_TOKEN)) { throw 'SONAR_TOKEN already exists; inspect metadata before replacing' }
if ($Resume -and -not ($variables | Where-Object { $_.key -eq 'SONAR_TOKEN' -and $_.masked -and -not $_.protected })) { throw 'Installed variable metadata changed' }
$ci = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'gitlab-sonar-acceptance.yml'))
$lint = Api POST 'projects/2/ci/lint' @{content=$ci;include_jobs=$true}
if (-not $lint.valid) { throw ('CI lint failed: '+($lint.errors -join '; ')) }
if ($PrepareOnly) {
    New-Item -ItemType Directory -Force $root | Out-Null
    $manifest = @{local_sha=$expectedLocal;remote_sha=$expectedRemote;branch=$branch;
        installer_sha256=(Get-FileHash (Join-Path $PSScriptRoot 'install-runner-sonar.py')).Hash;
        ci_sha256=(Get-FileHash (Join-Path $PSScriptRoot 'gitlab-sonar-acceptance.yml')).Hash;
        wrapper_sha256=(Get-FileHash $PSCommandPath).Hash;ci_lint_valid=$lint.valid;
        runner_paused=[bool]$runner.paused;variable_absent=$true}
    Save $manifest 'manifest.json'
    $manifest | ConvertTo-Json
    exit 0
}
if (-not $Resume) {
$manifest = Get-Content -Raw (Join-Path $root 'manifest.json') | ConvertFrom-Json
if ($manifest.installer_sha256 -ne (Get-FileHash (Join-Path $PSScriptRoot 'install-runner-sonar.py')).Hash -or
    $manifest.ci_sha256 -ne (Get-FileHash (Join-Path $PSScriptRoot 'gitlab-sonar-acceptance.yml')).Hash -or
    $manifest.wrapper_sha256 -ne (Get-FileHash $PSCommandPath).Hash) { throw 'Prepared package changed' }
Registry
$secretJson = & $ssh @sshArgs 'cat /srv/v8-ci-gitlab/work/sonar-acceptance-20261026/analysis-token.json'
NativeCheck
$sonarToken = ($secretJson | ConvertFrom-Json).token
$secretJson = $null
if (-not $sonarToken) { throw 'Analysis token missing' }
$restorePause = $true
$null = Api PUT 'runners/1' @{paused=$true}
try {
    if (@(Api GET 'runners/1/jobs?status=running&per_page=100').Count) { throw 'Job started during drain; no deployment applied' }
    Registry
    $restorePause = $false
    $installResult = Get-Content -Raw (Join-Path $PSScriptRoot 'install-runner-sonar.py') | & $ssh @sshArgs 'python3 -'
    NativeCheck
    $receipt = $installResult | ConvertFrom-Json
    if ($receipt.installed -ne '0.1.19' -or -not $receipt.runner_unchanged) { throw 'Deployment receipt invalid' }
    Save $receipt 'installation.json'
    $restorePause = $true
    $null = Api POST 'projects/2/variables' @{key='SONAR_TOKEN';value=$sonarToken;masked=$true;protected=$false;environment_scope='*';variable_type='env_var'}
} finally {
    $sonarToken = $null
    if ($restorePause) { $null = Api PUT 'runners/1' @{paused=[bool]$runner.paused} }
    else { Write-Warning 'Runner remains paused: inspect deployment/rollback before resuming.' }
}
& git -C $example push -o ci.skip origin 'develop:develop'
NativeCheck
}
$acceptanceConfig = [IO.File]::ReadAllText((Join-Path $example 'v8ci.yaml')) + "`n  sonar-acceptance:`n    - sonar.scan`n"
$commitBody = @{branch=$branch;commit_message='ci: isolate Sonar acceptance';actions=@(@{action='update';file_path='.gitlab-ci.yml';content=$ci},@{action='update';file_path='v8ci.yaml';content=$acceptanceConfig})}
if (-not $Resume) { $commitBody.start_branch='develop' }
$created = Api POST 'projects/2/repository/commits' $commitBody
Save @{branch=$branch;sha=$created.id} 'branch.json'
function Start-Pipeline([bool]$Failure) {
    $p = Api POST 'projects/2/pipeline' @{ref=$branch;variables=@(@{key='V8_CI_ACCEPTANCE_FAIL';value=$(if ($Failure) {'1'} else {'0'})})}
    Save $p "pipeline-$($p.id).json"
    Write-Output $p
}
function Wait-Job([int]$Id) {
    $deadline = (Get-Date).AddMinutes(15)
    do {
        $j = Api GET "projects/2/jobs/$Id"
        if ($j.status -in @('success','failed','canceled','skipped')) { Save $j "job-$Id.json"; return $j }
        if ((Get-Date) -gt $deadline) { throw "Job $Id timed out; inspect without launching further mutations" }
        Start-Sleep -Seconds 5
    } while ($true)
}
function Pipeline-Job($Pipeline) {
    $deadline = (Get-Date).AddMinutes(2)
    do {
        $jobs = @(Api GET "projects/2/pipelines/$($Pipeline.id)/jobs")
        if ($jobs.Count -eq 1 -and $jobs[0].name -eq 'sonar_acceptance') { return $jobs[0] }
        if ((Get-Date) -gt $deadline) { throw 'Expected exactly one Sonar acceptance job' }
        Start-Sleep -Seconds 2
    } while ($true)
}
function Check-Job($Job, [bool]$Failure) {
    $expected = if ($Failure) {'failed'} else {'success'}
    if ($Job.status -ne $expected) { throw "Unexpected status $($Job.status) for job $($Job.id)" }
    $uri = "https://gitlab.kpkrs.ru/api/v4/projects/2/jobs/$($Job.id)/artifacts/build/sonar/annotations.json"
    $response = Invoke-WebRequest -Headers $headers -Uri $uri -SkipHttpErrorCheck
    if ($Failure) {
        if ([int]$response.StatusCode -ne 404) { throw 'Failed job retained annotations or artifact query failed' }
    } else {
        if ([int]$response.StatusCode -ne 200) { throw 'Annotations artifact missing' }
        $content = if ($response.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($response.Content) } else { $response.Content }
        $annotation = $content | ConvertFrom-Json
        $links = @($annotation.PSObject.Properties.Value | ForEach-Object { $_ } | Where-Object { $_.external_link })
        if ($links.Count -ne 1 -or $links[0].external_link.url -notlike 'http://192.168.1.59:9000/dashboard?*') { throw 'Unexpected annotation link' }
        Save $annotation "annotations-$($Job.id).json"
    }
    Save @{id=$Job.id;status=$Job.status;web_url=$Job.web_url;pipeline=$Job.pipeline.id;sha=$Job.commit.id;annotations_present=(-not $Failure)} "verified-$($Job.id).json"
    Write-Host "PASS job $($Job.id) $($Job.status) annotations=$(-not $Failure)"
}
$success = Start-Pipeline $false
$job = Wait-Job (Pipeline-Job $success).id
Check-Job $job $false
$failure = Start-Pipeline $true
$failedJob = Wait-Job (Pipeline-Job $failure).id
Check-Job $failedJob $true
$retried = Api POST "projects/2/jobs/$($failedJob.id)/retry"
$retryJob = Wait-Job $retried.id
Check-Job $retryJob $true
$parallel1 = Start-Pipeline $false
$parallel2 = Start-Pipeline $false
$j1 = Pipeline-Job $parallel1
$j2 = Pipeline-Job $parallel2
Check-Job (Wait-Job $j1.id) $false
Check-Job (Wait-Job $j2.id) $false
Save @{success_pipeline=$success.web_url;failure_pipeline=$failure.web_url;retry_job=$retryJob.web_url;parallel=@($parallel1.web_url,$parallel2.web_url);branch=$branch;sha=$created.id} 'summary.json'
Get-Content (Join-Path $root 'summary.json')
