[CmdletBinding()]
param(
    [string]$ZwcadDir = $(if ($env:ZWCAD_DIR) { $env:ZWCAD_DIR } else { 'E:\software\zwcad' }),
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $repositoryRoot 'zwcad-control-mcp.slnx'
$serverProject = Join-Path $repositoryRoot 'src\Zwcad.ControlMcp.Server\Zwcad.ControlMcp.Server.csproj'
$distDirectory = Join-Path $repositoryRoot 'dist\zwcad-control-mcp-portable'

if (-not (Test-Path -LiteralPath (Join-Path $ZwcadDir 'ZwManaged.dll'))) {
    throw "ZWCAD SDK assemblies were not found in '$ZwcadDir'. Pass -ZwcadDir explicitly."
}

$net48RefDir = $env:NET48_REFERENCE_DIR
if ([string]::IsNullOrWhiteSpace($net48RefDir)) {
    $net48RefDir = 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
}
$net48Assemblies = @(
    'mscorlib.dll',
    'System.dll',
    'System.Core.dll',
    'System.Xml.dll',
    'Microsoft.CSharp.dll',
    'System.Windows.Forms.dll',
    'System.Drawing.dll',
    'System.Numerics.dll',
    'System.Runtime.Serialization.dll'
)
foreach ($assembly in $net48Assemblies) {
    if (-not (Test-Path -LiteralPath (Join-Path $net48RefDir $assembly))) {
        throw "net48 reference assembly '$assembly' was not found in '$net48RefDir'. Install the .NET Framework 4.8 Targeting Pack or set NET48_REFERENCE_DIR."
    }
}

$env:ZWCAD_DIR = $ZwcadDir
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$zwcadProperty = "-p:ZwcadDir=$ZwcadDir"

Write-Host '[1/5] Running dotnet test ...'
dotnet test $solution -c $Configuration --nologo $zwcadProperty
if ($LASTEXITCODE -ne 0) {
    throw 'dotnet test failed.'
}

$distFull = [System.IO.Path]::GetFullPath($distDirectory)
$expectedLeaf = 'zwcad-control-mcp-portable'
if ((Split-Path -Leaf $distFull) -ne $expectedLeaf) {
    throw "Refusing to clean unexpected dist path '$distFull'."
}
if (Test-Path -LiteralPath $distFull) {
    Remove-Item -LiteralPath $distFull -Recurse -Force
}

Write-Host '[2/5] Publishing server ...'
dotnet publish $serverProject -c $Configuration --nologo -o $distFull $zwcadProperty
if ($LASTEXITCODE -ne 0) {
    throw 'dotnet publish failed.'
}

# PDFtoImage ships native assets for many platforms; keep Windows x64 only.
$unusedNativeDirectories = @(
    'arm', 'arm64', 'loongarch64',
    'musl-arm', 'musl-arm64', 'musl-loongarch64', 'musl-riscv64', 'musl-x64', 'musl-x86',
    'riscv64')
foreach ($directoryName in $unusedNativeDirectories) {
    $unusedDirectory = Join-Path $distFull $directoryName
    if (Test-Path -LiteralPath $unusedDirectory) {
        Remove-Item -LiteralPath $unusedDirectory -Recurse -Force
    }
}
Get-ChildItem -LiteralPath $distFull -Recurse -File |
    Where-Object { $_.Extension -in @('.so', '.dylib') } |
    Remove-Item -Force

Write-Host '[3/5] Copying plugin, config and ref assemblies ...'
$pluginSource = Join-Path $repositoryRoot "src\Zwcad.ControlMcp.Plugin\bin\$Configuration\net48"
$pluginTarget = Join-Path $distFull 'plugin'
New-Item -ItemType Directory -Path $pluginTarget -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $pluginSource 'Zwcad.ControlMcp.Plugin.dll') -Destination $pluginTarget -Force
Copy-Item -LiteralPath (Join-Path $pluginSource 'Zwcad.ControlMcp.Contracts.dll') -Destination $pluginTarget -Force

Copy-Item -LiteralPath (Join-Path $repositoryRoot 'examples\zwcad-control-mcp.json') `
    -Destination (Join-Path $distFull 'zwcad-control-mcp.json') -Force

$refTarget = Join-Path $distFull 'ref\net48'
New-Item -ItemType Directory -Path $refTarget -Force | Out-Null
foreach ($assembly in $net48Assemblies) {
    Copy-Item -LiteralPath (Join-Path $net48RefDir $assembly) -Destination $refTarget -Force
}

Write-Host '[4/5] Copying deploy script ...'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'deploy-on-new-pc.ps1') `
    -Destination (Join-Path $distFull 'deploy-on-new-pc.ps1') -Force

Write-Host '[5/5] Verifying package ...'
$required = @(
    'zwcad-control-mcp.exe',
    'zwcad-control-mcp.json',
    'deploy-on-new-pc.ps1',
    'plugin\Zwcad.ControlMcp.Plugin.dll',
    'plugin\Zwcad.ControlMcp.Contracts.dll'
)
foreach ($relative in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $distFull $relative))) {
        throw "Portable package is missing required file: $relative"
    }
}
foreach ($assembly in $net48Assemblies) {
    if (-not (Test-Path -LiteralPath (Join-Path $refTarget $assembly))) {
        throw "Portable package is missing ref\net48\$assembly"
    }
}

Write-Host ''
Write-Host 'Portable package ready:'
Write-Host "  $distFull"
Write-Host "  server: $distFull\zwcad-control-mcp.exe"
Write-Host "  plugin: $distFull\plugin\Zwcad.ControlMcp.Plugin.dll"
Write-Host "  refs:   $refTarget"