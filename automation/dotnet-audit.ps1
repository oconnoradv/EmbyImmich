param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string] $Project,

    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string] $NuGetConfig
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Project -PathType Leaf)) {
    throw "Project or solution does not exist: $Project"
}
if (-not (Test-Path -LiteralPath $NuGetConfig -PathType Leaf)) {
    throw "NuGet configuration does not exist: $NuGetConfig"
}

$settings = New-Object System.Xml.XmlReaderSettings
$settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
$settings.XmlResolver = $null
$reader = [System.Xml.XmlReader]::Create((Resolve-Path -LiteralPath $NuGetConfig).Path, $settings)
try {
    $configuration = New-Object System.Xml.XmlDocument
    $configuration.XmlResolver = $null
    $configuration.Load($reader)
}
finally {
    $reader.Dispose()
}

$sources = $configuration.SelectSingleNode('/configuration/auditSources')
$cleared = $false
$activeSources = @{}
if ($null -ne $sources) {
    foreach ($node in $sources.ChildNodes) {
        if ($node.NodeType -ne [System.Xml.XmlNodeType]::Element) { continue }
        if ($node.Name -eq 'clear') {
            $cleared = $true
            $activeSources.Clear()
        }
        elseif ($node.Name -eq 'add') {
            $key = $node.GetAttribute('key')
            $value = $node.GetAttribute('value')
            if ([string]::IsNullOrWhiteSpace($key) -or [string]::IsNullOrWhiteSpace($value)) {
                throw 'Each audit source needs a nonempty key and value.'
            }
            $activeSources[$key] = $value
        }
        elseif ($node.Name -eq 'remove') {
            $activeSources.Remove($node.GetAttribute('key'))
        }
    }
}
if (-not $cleared -or $activeSources.Count -eq 0) {
    throw 'The supplied NuGet configuration must explicitly clear and add auditSources.'
}

$sdkOutput = @(& dotnet --version)
if ($LASTEXITCODE -ne 0 -or $sdkOutput.Count -ne 1 -or
    $sdkOutput[0] -notmatch '^\d+\.\d+\.\d+$') {
    throw 'Unable to determine a supported stable .NET SDK version.'
}
$sdk = [version] $sdkOutput[0]
if ($sdk -lt [version] '9.0.300') {
    throw "A stable .NET SDK 9.0.300 or later is required; found $sdk."
}

Write-Host "Auditing $Project using .NET SDK $sdk and explicit audit sources."
& dotnet restore $Project --configfile $NuGetConfig `
    '-p:NuGetAudit=true' '-p:NuGetAuditMode=all' '-p:NuGetAuditLevel=low' `
    '-p:NoWarn=' '-warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904,NU1905'
if ($LASTEXITCODE -ne 0) {
    throw "Dependency restore or audit failed with exit code $LASTEXITCODE."
}
Write-Host 'NuGet restore and audit completed. Review the documented coverage limitations.'
