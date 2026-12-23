$ErrorActionPreference = 'Stop'
$script = Join-Path (Split-Path $PSScriptRoot -Parent) 'dotnet-audit.ps1'
$temp = Join-Path ([System.IO.Path]::GetTempPath()) ("release-check-tests-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $temp | Out-Null
$project = Join-Path $temp 'test.csproj'
$config = Join-Path $temp 'NuGet.Config'
Set-Content -LiteralPath $project -Value '<Project />'
Set-Content -LiteralPath $config -Value '<configuration><auditSources><clear/><add key="audit" value="https://example.test/v3/index.json"/></auditSources></configuration>'

$global:fakeSdk = '9.0.300'
$global:fakeRestoreExit = 0
$global:restoreArguments = @()
function global:dotnet {
    if ($args[0] -eq '--version') {
        $global:LASTEXITCODE = 0
        return $global:fakeSdk
    }
    if ($args[0] -eq 'restore') {
        $global:restoreArguments = $args
        $global:LASTEXITCODE = $global:fakeRestoreExit
        return
    }
    throw "Unexpected dotnet invocation: $args"
}

function Assert-Fails([scriptblock] $Action, [string] $Expected) {
    $failed = $false
    try { & $Action } catch {
        if ($_.Exception.Message -notlike "*$Expected*") { throw }
        $failed = $true
    }
    if (-not $failed) { throw "Expected failure containing: $Expected" }
}

try {
    & $script -Project $project -NuGetConfig $config
    foreach ($expected in @('-p:NuGetAudit=true', '-p:NuGetAuditMode=all',
            '-p:NuGetAuditLevel=low', '-p:NoWarn=',
            '-warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904,NU1905')) {
        if ($global:restoreArguments -notcontains $expected) {
            throw "Restore is missing $expected"
        }
    }
    $global:fakeRestoreExit = 1
    Assert-Fails { & $script -Project $project -NuGetConfig $config } 'audit failed'
    $global:fakeRestoreExit = 0
    $global:fakeSdk = '8.0.400'
    Assert-Fails { & $script -Project $project -NuGetConfig $config } '9.0.300 or later'
    $global:fakeSdk = '9.0.300'
    Set-Content -LiteralPath $config -Value '<configuration><packageSources><add key="x" value="y"/></packageSources></configuration>'
    Assert-Fails { & $script -Project $project -NuGetConfig $config } 'auditSources'
    Set-Content -LiteralPath $config -Value '<configuration><auditSources><add key="x" value="y"/><clear/></auditSources></configuration>'
    Assert-Fails { & $script -Project $project -NuGetConfig $config } 'auditSources'
    Set-Content -LiteralPath $config -Value '<configuration><auditSources><clear/><add key="x" value=" "/></auditSources></configuration>'
    Assert-Fails { & $script -Project $project -NuGetConfig $config } 'nonempty'
    Set-Content -LiteralPath $config -Value '<!DOCTYPE x [<!ENTITY x SYSTEM "file:///nonexistent">]><configuration>&x;</configuration>'
    Assert-Fails { & $script -Project $project -NuGetConfig $config } 'DTD'
    Assert-Fails { & $script -Project (Join-Path $temp 'missing.csproj') -NuGetConfig $config } 'does not exist'
    Write-Host 'All dotnet-audit tests passed.'
}
finally {
    Remove-Item -LiteralPath Function:\dotnet -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $project, $config -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue
}
