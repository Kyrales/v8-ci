Describe 'build-release.ps1' {
    It 'exposes the documented version parameter' {
        $script = Join-Path $PSScriptRoot '..' 'build-release.ps1'
        Test-Path -LiteralPath $script | Should Be $true
        (Get-Content -Raw -LiteralPath $script) | Should Match '\[string\]\$Version'
    }
}
