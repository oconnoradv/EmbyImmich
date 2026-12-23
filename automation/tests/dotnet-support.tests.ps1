$ErrorActionPreference = 'Stop'
$script = Join-Path (Split-Path $PSScriptRoot -Parent) 'dotnet-support.ps1'
$temp = Join-Path ([System.IO.Path]::GetTempPath()) ("release-support-tests-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $temp | Out-Null
$project = Join-Path $temp 'app.csproj'
$dependency = Join-Path $temp 'library.csproj'
$solution = Join-Path $temp 'app.sln'
Set-Content -LiteralPath $project, $dependency, $solution -Value 'fixture'

$global:fakeSdk = '10.0.405'
$global:fakeFrameworks = @{}
$global:fakeFrameworks[$project] = 'net10.0'
$global:fakeFrameworks[$dependency] = 'netstandard2.0'
$global:fakeReferences = @{}
$global:fakeReferences[$project] = @($dependency)
$global:fakeReferences[$dependency] = @()
$global:offline = $false
$global:missingItems = $false
$global:fakeMetadata = [pscustomobject] @{
    'releases-index' = @(
        [pscustomobject] @{ 'channel-version' = '10.0'; 'support-phase' = 'active'; 'eol-date' = '2999-11-14'; 'latest-sdk' = '10.0.405' },
        [pscustomobject] @{ 'channel-version' = '9.0'; 'support-phase' = 'eol'; 'eol-date' = '2000-11-10'; 'latest-sdk' = '9.0.321' },
        [pscustomobject] @{ 'channel-version' = '8.0'; 'support-phase' = 'eol'; 'eol-date' = '2000-11-10'; 'latest-sdk' = '8.0.428' }
    )
}

function global:Invoke-RestMethod {
    param($Uri, $Headers, $TimeoutSec)
    if ($global:offline) { throw 'network unavailable' }
    return $global:fakeMetadata
}
function global:dotnet {
    if ($args[0] -eq '--version') {
        $global:LASTEXITCODE = 0
        return $global:fakeSdk
    }
    if ($args[0] -eq 'sln') {
        $global:LASTEXITCODE = 0
        return @('Project(s)', '----------', 'app.csproj')
    }
    if ($args[0] -eq 'msbuild') {
        $global:LASTEXITCODE = 0
        $path = $args[1]
        if ($args[2] -like '-getProperty:*') {
            return (@{ Properties = @{ TargetFramework = ''; TargetFrameworks = $global:fakeFrameworks[$path] } } | ConvertTo-Json -Depth 6)
        }
        if ($global:missingItems) { return '{}' }
        $target = @($args | Where-Object { $_ -like '-property:TargetFramework=*' })[0]
        $referenceKey = "$path|$target"
        $list = if ($global:fakeReferences.ContainsKey($referenceKey)) {
            $global:fakeReferences[$referenceKey]
        } else {
            $global:fakeReferences[$path]
        }
        $references = @($list | ForEach-Object { @{ FullPath = $_ } })
        return (@{ Items = @{ ProjectReference = $references } } | ConvertTo-Json -Depth 6)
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
    & $script -Project $solution
    $global:fakeFrameworks[$project] = 'net10.0;net8.0-windows'
    Assert-Fails { & $script -Project $project } '.NET 8.0 is unsupported'
    $global:fakeFrameworks[$project] = 'net10.0'
    $global:fakeFrameworks[$dependency] = 'net8.0'
    Assert-Fails { & $script -Project $project } '.NET 8.0 is unsupported'
    $global:fakeFrameworks[$dependency] = 'netstandard2.0'
    $global:fakeFrameworks[$project] = 'net10.0;netstandard2.0'
    $global:fakeReferences[$project] = @()
    $global:fakeReferences["$project|-property:TargetFramework=netstandard2.0"] = @($dependency)
    $global:fakeFrameworks[$dependency] = 'net8.0'
    Assert-Fails { & $script -Project $project } '.NET 8.0 is unsupported'
    $global:fakeReferences.Remove("$project|-property:TargetFramework=netstandard2.0")
    $global:fakeReferences[$project] = @($dependency)
    $global:fakeFrameworks[$dependency] = 'netstandard2.0'
    $global:fakeFrameworks[$project] = 'net10.0'
    $global:fakeSdk = '9.0.321'
    Assert-Fails { & $script -Project $project } '.NET 9.0 is unsupported'
    $global:fakeSdk = '10.0.300'
    Assert-Fails { & $script -Project $project } 'not the latest SDK'
    $global:fakeSdk = '10.0.405'
    $global:fakeFrameworks[$project] = 'net48'
    Assert-Fails { & $script -Project $project } 'Cannot determine runtime support'
    $global:fakeFrameworks[$project] = 'netstandard8.0'
    Assert-Fails { & $script -Project $project } 'Cannot determine runtime support'
    $global:fakeFrameworks[$project] = 'net12.0'
    Assert-Fails { & $script -Project $project } 'Cannot determine Microsoft support status'
    $global:fakeFrameworks[$project] = 'net10.0'
    $global:fakeMetadata.'releases-index'[0].'eol-date' = '2000-01-01'
    Assert-Fails { & $script -Project $project } '.NET 10.0 is unsupported'
    $global:fakeMetadata.'releases-index'[0].'eol-date' = '2999-11-14'
    $global:offline = $true
    Assert-Fails { & $script -Project $project } 'Unable to retrieve'
    $global:offline = $false
    $global:missingItems = $true
    Assert-Fails { & $script -Project $project } 'Missing MSBuild project reference data'
    Write-Host 'All dotnet-support tests passed.'
}
finally {
    Remove-Item -LiteralPath Function:\dotnet, Function:\Invoke-RestMethod -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $project, $dependency, $solution -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue
}
