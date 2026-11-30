<#
.SYNOPSIS
    Simplified Windows-first Azure deployment for the Aircraft Return Readiness demo.
.DESCRIPTION
    Drives scripts/deploy-demo.py using your local Azure CLI sign-in (`az login`) and Terraform.
    The default all runs six stages: bootstrap, platform, prepare-app, agents, assurance, and app.
    Without -DryRun, all includes live Foundry evaluation and red teaming and may incur costs.
    The app stage activates without verifying the image signature. Do not deploy until a
    separately authorized, source-bound, signature-gated activation path is established.
    Use the Python entry point to run assurance independently. Replace example placeholders.
.EXAMPLE
    .\scripts\deploy-demo.ps1 -Prefix demo1 -Stage all -DryRun -ExecutorVnetCidr '<executor-vnet-cidr>' -ExecutorSubnetCidr '<executor-subnet-cidr>' -AppVnetCidr '<application-vnet-cidr>' -GitHubOidcSubjectPrefix 'repo:<owner>@<owner-id>/<repository>@<repository-id>' -SigningCertificateSubject '<signing-subject>'
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[a-z][a-z0-9]{2,9}$')]
    [string]$Prefix = 'demo1',

    [ValidateSet('all', 'bootstrap', 'platform', 'prepare-app', 'agents', 'app', 'destroy')]
    [string]$Stage = 'all',

    [string]$Location = '',
    [switch]$AllowMyIp,
    [string]$PresenterCidrs = '',
    # Deprecated compatibility input. The value is forwarded only through the child environment.
    [string]$Passcode = '',
    [int]$BudgetAmount = 250,
    [string]$SshKey = '',
    [string]$ExecutorVnetCidr = '',
    [string]$ExecutorSubnetCidr = '',
    [string]$AppVnetCidr = '',
    [string]$RepoUrl = '',
    [string]$GitRef = '',
    [string]$GitHubOidcSubjectPrefix = '',
    [string]$SigningCertificateSubject = '',
    # Optional VNet resource ID (for example a dev VM's VNet) to peer with the private demo network.
    [string]$OperatorVnetId = '',
    [switch]$Destroy,
    [switch]$IncludeBootstrap,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

$python = Get-Command python -ErrorAction SilentlyContinue
if (-not $python) { $python = Get-Command python3 -ErrorAction SilentlyContinue }
if (-not $python) { throw 'Python 3 is required on PATH to run scripts/deploy-demo.py.' }

$effectiveStage = if ($Destroy) { 'destroy' } else { $Stage }
$argsList = @(
    (Join-Path $PSScriptRoot 'deploy-demo.py'),
    '--prefix', $Prefix,
    '--stage', $effectiveStage,
    '--budget-amount', "$BudgetAmount"
)

if ($Location) { $argsList += @('--location', $Location) }
if ($AllowMyIp) { $argsList += '--allow-my-ip' }
if ($PresenterCidrs) { $argsList += @('--presenter-cidrs', $PresenterCidrs) }
if ($SshKey) { $argsList += @('--ssh-key', $SshKey) }
if ($ExecutorVnetCidr) { $argsList += @('--executor-vnet-cidr', $ExecutorVnetCidr) }
if ($ExecutorSubnetCidr) { $argsList += @('--executor-subnet-cidr', $ExecutorSubnetCidr) }
if ($AppVnetCidr) { $argsList += @('--app-vnet-cidr', $AppVnetCidr) }
if ($RepoUrl) { $argsList += @('--repo-url', $RepoUrl) }
if ($GitRef) { $argsList += @('--git-ref', $GitRef) }
if ($GitHubOidcSubjectPrefix) { $argsList += @('--github-oidc-subject-prefix', $GitHubOidcSubjectPrefix) }
if ($SigningCertificateSubject) { $argsList += @('--signing-certificate-subject', $SigningCertificateSubject) }
if ($OperatorVnetId) { $argsList += @('--operator-vnet-id', $OperatorVnetId) }
if ($IncludeBootstrap) { $argsList += '--include-bootstrap' }
if ($DryRun) { $argsList += '--dry-run' }

$previousPasscode = $env:AIRLINEDEMO_PASSCODE
if ($Passcode) {
    Write-Warning '-Passcode is deprecated. Prefer AIRLINEDEMO_PASSCODE or --passcode-stdin for deploy-demo.py.'
    $env:AIRLINEDEMO_PASSCODE = $Passcode
}
try {
    & $python.Source @argsList
    exit $LASTEXITCODE
}
finally {
    $env:AIRLINEDEMO_PASSCODE = $previousPasscode
}
