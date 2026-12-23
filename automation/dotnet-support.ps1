param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string] $Project,

    [ValidateNotNullOrEmpty()]
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$metadataUrl = 'https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/releases-index.json'
if (-not (Test-Path -LiteralPath $Project -PathType Leaf)) {
    throw "Project or solution does not exist: $Project"
}

$sdkOutput = @(& dotnet --version)
if ($LASTEXITCODE -ne 0 -or $sdkOutput.Count -ne 1 -or
    $sdkOutput[0] -notmatch '^\d+\.\d+\.\d+$') {
    throw 'Unable to determine a stable .NET SDK version.'
}
$sdk = [version] $sdkOutput[0]
if ($sdk -lt [version] '9.0.300') {
    throw "A stable .NET SDK 9.0.300 or later is required; found $sdk."
}

try {
    $metadata = Invoke-RestMethod -Uri $metadataUrl -Headers @{ 'Cache-Control' = 'no-cache' } -TimeoutSec 30
}
catch {
    throw "Unable to retrieve Microsoft .NET support metadata: $($_.Exception.Message)"
}
$channels = @($metadata.'releases-index')
if ($channels.Count -eq 0 -or $null -eq $channels[0]) {
    throw 'Microsoft .NET support metadata has no release channels.'
}

function Get-SupportedChannel([string] $Channel) {
    $matches = @($channels | Where-Object { $_.'channel-version' -eq $Channel })
    if ($matches.Count -ne 1) {
        throw "Cannot determine Microsoft support status for .NET $Channel."
    }
    $entry = $matches[0]
    $endDate = [datetime]::MinValue
    if (-not [datetime]::TryParseExact([string] $entry.'eol-date', 'yyyy-MM-dd',
            [System.Globalization.CultureInfo]::InvariantCulture,
            [System.Globalization.DateTimeStyles]::None, [ref] $endDate)) {
        throw "Invalid or missing end-of-support date for .NET $Channel."
    }
    if ($entry.'support-phase' -notin @('active', 'maintenance') -or
        [datetime]::UtcNow.Date -ge $endDate.Date) {
        throw ".NET $Channel is unsupported (phase: $($entry.'support-phase'); end date: $($entry.'eol-date'))."
    }
    return $entry
}

$sdkChannel = Get-SupportedChannel "$($sdk.Major).$($sdk.Minor)"
if ($sdkChannel.'latest-sdk' -notmatch '^\d+\.\d+\.\d+$' -or
    $sdkOutput[0] -ne $sdkChannel.'latest-sdk') {
    throw "SDK $sdk is not the latest SDK in its channel ($($sdkChannel.'latest-sdk')); support cannot be established by this check."
}

$projectPath = (Resolve-Path -LiteralPath $Project).Path
$pending = New-Object 'System.Collections.Generic.Queue[string]'
if ($projectPath -match '\.slnx?$') {
    $solutionOutput = @(& dotnet sln $projectPath list)
    if ($LASTEXITCODE -ne 0 -or $solutionOutput.Count -lt 3) {
        throw "Cannot enumerate projects in solution: $projectPath"
    }
    $solutionDirectory = Split-Path -Parent $projectPath
    foreach ($line in $solutionOutput | Select-Object -Skip 2) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $relative = $line.Trim()
        if ($relative -notmatch '\.(cs|fs|vb)proj$') {
            throw "Unsupported solution entry: $relative"
        }
        $pending.Enqueue([System.IO.Path]::GetFullPath((Join-Path $solutionDirectory $relative)))
    }
}
elseif ($projectPath -match '\.(cs|fs|vb)proj$') {
    $pending.Enqueue($projectPath)
}
else {
    throw "Unsupported project or solution type: $projectPath"
}
if ($pending.Count -eq 0) { throw 'No projects found to assess.' }

$seen = @{}
$checkedFrameworks = @{}
while ($pending.Count -gt 0) {
    $path = $pending.Dequeue()
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Referenced project does not exist: $path"
    }
    $path = (Resolve-Path -LiteralPath $path).Path
    if ($seen.ContainsKey($path)) { continue }
    $seen[$path] = $true

    $output = @(& dotnet msbuild $path '-getProperty:TargetFramework,TargetFrameworks' `
        "-property:Configuration=$Configuration")
    if ($LASTEXITCODE -ne 0) { throw "Cannot evaluate target frameworks: $path" }
    try { $properties = ($output -join "`n" | ConvertFrom-Json).Properties }
    catch { throw "Invalid MSBuild target framework output: $path" }
    $declared = if ($properties.TargetFrameworks) { $properties.TargetFrameworks } else { $properties.TargetFramework }
    $frameworks = @($declared -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($frameworks.Count -eq 0) { throw "No target frameworks could be evaluated: $path" }
    foreach ($framework in $frameworks) {
        $framework = $framework.Trim().ToLowerInvariant()
        if ($framework -match '^netstandard(?:1\.[0-6]|2\.[01])$') {
            Write-Host "$path targets $framework (API standard; assess actual hosts separately)."
        }
        elseif ($framework -match '^netcoreapp([1-3]\.\d+)$' -or
            $framework -match '^net((?:[5-9]|\d{2,})\.\d+)(?:-[a-z0-9.]+)?$') {
            $channel = $Matches[1]
            if (-not $checkedFrameworks.ContainsKey($channel)) {
                [void] (Get-SupportedChannel $channel)
                $checkedFrameworks[$channel] = $true
            }
            Write-Host "$path targets supported .NET channel $channel ($framework)."
        }
        else {
            throw "Cannot determine runtime support for target '$framework' in $path."
        }

        $references = @(& dotnet msbuild $path '-getItem:ProjectReference' `
            "-property:Configuration=$Configuration" "-property:TargetFramework=$framework")
        if ($LASTEXITCODE -ne 0) { throw "Cannot evaluate project references: $path ($framework)" }
        try { $result = $references -join "`n" | ConvertFrom-Json }
        catch { throw "Invalid MSBuild project reference output: $path ($framework)" }
        if ($null -eq $result.Items -or
            $null -eq $result.Items.PSObject.Properties['ProjectReference']) {
            throw "Missing MSBuild project reference data: $path ($framework)"
        }
        $items = $result.Items.ProjectReference
        foreach ($item in $items) {
            if ([string]::IsNullOrWhiteSpace($item.FullPath)) {
                throw "A project reference has no full path: $path ($framework)"
            }
            $pending.Enqueue([string] $item.FullPath)
        }
    }
}
Write-Host "Support metadata: $metadataUrl; checked $([datetime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'))."
Write-Host 'Assess actual deployed runtimes, patch levels, platforms, and host applications separately.'
