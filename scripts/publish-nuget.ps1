param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [string]$OutputDir = "",
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $root 'artifacts\release-nupkg'
}

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z\.-]+)?(\+[0-9A-Za-z\.-]+)?$') {
    throw "Version '$Version' is not a valid SemVer string (e.g. 1.0.0-preview.1 or 1.0.0)."
}

if (-not $DryRun -and [string]::IsNullOrWhiteSpace($env:NUGET_API_KEY)) {
    throw "Set `$env:NUGET_API_KEY before publishing (or pass -DryRun to pack and verify only)."
}

if (Test-Path $OutputDir) { Remove-Item $OutputDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$packages = @(
    'Abstractions',
    'Core',
    'AspNetCore',
    'EntityFrameworkCore',
    'Caching',
    'BackgroundJobs',
    'Observability',
    'ControlPlane',
    'Analyzers'
)

Write-Host "Packing 9 MultiTenantSaas packages at version '$Version'..." -ForegroundColor Cyan
foreach ($p in $packages) {
    $csproj = Join-Path $root "src\MultiTenantSaas.$p\MultiTenantSaas.$p.csproj"
    dotnet pack $csproj -c Release -p:Version=$Version -o $OutputDir --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed for MultiTenantSaas.$p" }
}

Write-Host ""
Write-Host "Packed packages:" -ForegroundColor Green
Get-ChildItem $OutputDir -Filter '*.nupkg' | Sort-Object Name | ForEach-Object {
    $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host ("  {0,-50} {1,7} B  sha256:{2}" -f $_.Name, $_.Length, $hash.Substring(0, 16))
}

if ($DryRun) {
    Write-Host ""
    Write-Host "DryRun complete — nothing was pushed to nuget.org." -ForegroundColor Yellow
    exit 0
}

Write-Host ""
Write-Host "Pushing packages to nuget.org..." -ForegroundColor Cyan
dotnet nuget push (Join-Path $OutputDir '*.nupkg') `
    --api-key $env:NUGET_API_KEY `
    --source https://api.nuget.org/v3/index.json `
    --skip-duplicate
if ($LASTEXITCODE -ne 0) { throw "dotnet nuget push failed." }

Write-Host "Published MultiTenantSaas.* $Version to nuget.org!" -ForegroundColor Green
