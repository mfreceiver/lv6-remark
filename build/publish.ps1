[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '..\dist'),
    [switch] $WithSymbols,
    [switch] $DryRun
)

$ErrorActionPreference = 'Stop'
$app = @{ OutputDirectory = $OutputDirectory; WithSymbols = $WithSymbols; DryRun = $DryRun }
& (Join-Path $PSScriptRoot 'build.ps1') @app
