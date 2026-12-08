<#
.SYNOPSIS
    Builds the self-contained sforge.exe and copies it into the sforge plugin.

.PARAMETER PluginRoot
    Folder of the sforge plugin repository. The executable goes to <PluginRoot>\tools\sforge.exe.

.PARAMETER SkipTests
    Publish without running the tests first.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PluginRoot,

    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

if (-not (Test-Path (Join-Path $PluginRoot '.claude-plugin\plugin.json'))) {
    throw "$PluginRoot is not the sforge plugin (no .claude-plugin\plugin.json)."
}

if (-not $SkipTests) {
    & dotnet test (Join-Path $repoRoot 'Sforge.slnx') --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; nothing was published.' }
}

$output = Join-Path $repoRoot 'artifacts\publish'
& dotnet publish (Join-Path $repoRoot 'src\Sforge.Cli') -c Release -o $output --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

# Not bin/: the claude.ai plugin directory refuses plugins with files in bin/.
$tools = Join-Path $PluginRoot 'tools'
New-Item -ItemType Directory -Force -Path $tools | Out-Null
Copy-Item (Join-Path $output 'sforge.exe') (Join-Path $tools 'sforge.exe') -Force

# Report the version that the plugin now carries.
$version = & (Join-Path $tools 'sforge.exe') --version
Write-Output "Published sforge $version to $tools"
