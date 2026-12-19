[CmdletBinding()]
param(
    [string]$TargetDir = $PSScriptRoot,
    [string]$ZwcadDir = ''
)

$ErrorActionPreference = 'Stop'
$targetFull = [System.IO.Path]::GetFullPath($TargetDir)
$serverPath = Join-Path $targetFull 'zwcad-control-mcp.exe'
if (-not (Test-Path -LiteralPath $serverPath)) {
    throw "zwcad-control-mcp.exe was not found in '$targetFull'. Run this script inside the portable folder."
}

Write-Host '[1/4] Unblocking downloaded files ...'
Get-ChildItem -LiteralPath $targetFull -Recurse -File |
    Unblock-File -ErrorAction SilentlyContinue

Write-Host '[2/4] Detecting ZWCAD installation ...'
$candidates = New-Object System.Collections.Generic.List[string]
if (-not [string]::IsNullOrWhiteSpace($ZwcadDir)) {
    $candidates.Add($ZwcadDir)
}
if ($env:ZWCAD_DIR) {
    $candidates.Add($env:ZWCAD_DIR)
}
try {
    $registryRoots = @(
        'HKLM:\SOFTWARE\ZWSOFT',
        'HKLM:\SOFTWARE\WOW6432Node\ZWSOFT',
        'HKCU:\SOFTWARE\ZWSOFT'
    )
    foreach ($root in $registryRoots) {
        if (Test-Path $root) {
            Get-ChildItem -Path $root -Recurse -ErrorAction SilentlyContinue |
                ForEach-Object {
                    $value = (Get-ItemProperty -Path $_.PSPath -ErrorAction SilentlyContinue).InstallPath
                    if ($value) {
                        $candidates.Add([string]$value)
                    }
                }
        }
    }
} catch {
    # Registry probing is best-effort.
}
$programFiles = @($env:ProgramFiles, ${env:ProgramFiles(x86)})
foreach ($base in $programFiles) {
    if ($base) {
        Get-ChildItem -Path (Join-Path $base 'ZWSOFT') -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -like 'ZWCAD*' } |
            ForEach-Object { $candidates.Add($_.FullName) }
    }
}
$candidates.Add('E:\software\zwcad')
$candidates.Add('D:\software\zwcad')
foreach ($drive in (Get-PSDrive -PSProvider FileSystem)) {
    $candidates.Add((Join-Path $drive.Root 'software\zwcad'))
}

$detected = $null
foreach ($candidate in ($candidates | Where-Object { $_ } | Select-Object -Unique)) {
    if (Test-Path -LiteralPath (Join-Path $candidate 'ZwManaged.dll')) {
        $detected = [System.IO.Path]::GetFullPath($candidate)
        break
    }
}
if (-not $detected) {
    Write-Warning 'ZWCAD installation was not detected automatically.'
    $manual = Read-Host 'Enter the ZWCAD install folder that contains ZwManaged.dll (leave empty to skip)'
    if ($manual -and (Test-Path -LiteralPath (Join-Path $manual 'ZwManaged.dll'))) {
        $detected = [System.IO.Path]::GetFullPath($manual)
    }
}
if ($detected) {
    Write-Host "  ZWCAD directory: $detected"
} else {
    Write-Warning 'ZWCAD_DIR was not resolved; the generated MCP config will omit the env block.'
}

Write-Host '[3/4] Updating zwcad-control-mcp.json ...'
$configPath = Join-Path $targetFull 'zwcad-control-mcp.json'
if (-not (Test-Path -LiteralPath $configPath)) {
    @'
{
  "data_directory": "data",
  "read_only": false,
  "protected_layers": ["Defpoints", "*红线*", "*底图*", "*地形*"]
}
'@ | Set-Content -LiteralPath $configPath -Encoding UTF8
}
$config = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
if (-not ($config.PSObject.Properties.Name -contains 'data_directory')) {
    $config | Add-Member -NotePropertyName 'data_directory' -NotePropertyValue 'data'
}
if (-not ($config.PSObject.Properties.Name -contains 'read_only')) {
    $config | Add-Member -NotePropertyName 'read_only' -NotePropertyValue $false
}
if (-not ($config.PSObject.Properties.Name -contains 'protected_layers')) {
    $config | Add-Member -NotePropertyName 'protected_layers' -NotePropertyValue @('Defpoints', '*红线*', '*底图*', '*地形*')
}
$config | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $configPath -Encoding UTF8

Write-Host '[4/4] Writing MCP client config template ...'
$envBlock = [ordered]@{}
if ($detected) {
    $envBlock['ZWCAD_DIR'] = $detected
}
$mcpConfig = [ordered]@{
    mcpServers = [ordered]@{
        'zwcad-control' = [ordered]@{
            command = $serverPath
            args = @()
            env = $envBlock
        }
    }
}
$mcpPath = Join-Path $targetFull 'mcp-config.generated.json'
$mcpConfig | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $mcpPath -Encoding UTF8

Write-Host ''
Write-Host 'Deployment preparation finished.'
Write-Host "  MCP config template: $mcpPath"
Write-Host "  Plugin DLL:          $targetFull\plugin\Zwcad.ControlMcp.Plugin.dll"
Write-Host ''
Write-Host 'Manual steps in ZWCAD:'
Write-Host '  1. OPTIONS -> Files -> Trusted Locations -> add the folder above containing the plugin DLL.'
Write-Host '  2. APPLOAD -> Startup Suite -> Contents -> Add -> select Zwcad.ControlMcp.Plugin.dll.'
Write-Host '  3. Restart ZWCAD and run ZWMCPSTATUS to confirm the plugin is listening.'
Write-Host '  4. Copy mcp-config.generated.json content into your AI client MCP settings.'