<#
.SYNOPSIS
    Redeploy a new application version and/or reseed demo data on existing Azure infrastructure.
.DESCRIPTION
    Drives scripts/redeploy-app.py using your local Azure CLI sign-in (`az login`).
    Runs private ACR build/push, optional EF Core migrations, and optional Azure SQL demo-data reset on
    the existing private executor VM (`vm-<prefix>-deploy`), then updates or restarts the Container App.
.EXAMPLE
    .\scripts\redeploy-app.ps1 -Prefix demo1
.EXAMPLE
    .\scripts\redeploy-app.ps1 -Prefix demo1 -Reseed
.EXAMPLE
    .\scripts\redeploy-app.ps1 -Prefix demo1 -ReseedOnly
.EXAMPLE
    .\scripts\redeploy-app.ps1 -Prefix demo1 -GitRef main -Reseed -SyncTerraform
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[a-z][a-z0-9]{2,9}$')]
    [string]$Prefix = 'demo1',

    [string]$RepoUrl = '',
    [string]$GitRef = '',
    [switch]$Reseed,
    [switch]$ReseedOnly,
    [switch]$RunMigrations,
    [switch]$SyncTerraform,
    [int]$HealthTimeout = 120,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

$python = Get-Command python -ErrorAction SilentlyContinue
if (-not $python) { $python = Get-Command python3 -ErrorAction SilentlyContinue }
if (-not $python) { throw 'Python 3 is required on PATH to run scripts/redeploy-app.py.' }

$argsList = @(
    (Join-Path $PSScriptRoot 'redeploy-app.py'),
    '--prefix', $Prefix,
    '--health-timeout', "$HealthTimeout"
)

if ($RepoUrl) { $argsList += @('--repo-url', $RepoUrl) }
if ($GitRef) { $argsList += @('--git-ref', $GitRef) }
if ($Reseed) { $argsList += '--reseed' }
if ($ReseedOnly) { $argsList += '--reseed-only' }
if ($RunMigrations) { $argsList += '--run-migrations' }
if ($SyncTerraform) { $argsList += '--sync-terraform' }
if ($DryRun) { $argsList += '--dry-run' }

& $python.Source @argsList
exit $LASTEXITCODE
