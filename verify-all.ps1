param(
    [switch]$SkipE2E
)

$ErrorActionPreference = 'Stop'
$root = 'C:\Projects\MultiTenantSaas'
$demosRoot = Join-Path $root 'demos'
$reportsDir = Join-Path $demosRoot 'artifacts\reports'
New-Item -ItemType Directory -Force -Path $reportsDir | Out-Null

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$summary = [ordered]@{
    startedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
    packageFeedVersion = '1.0.2-demo.1'
    steps = @()
}

function Run-Step([string]$name, [scriptblock]$action) {
    Write-Host ""
    Write-Host "=== $name ===" -ForegroundColor Cyan
    $stepSw = [System.Diagnostics.Stopwatch]::StartNew()
    & $action
    if ($LASTEXITCODE -ne 0) {
        throw "Step '$name' failed with exit code $LASTEXITCODE."
    }
    $stepSw.Stop()
    $summary.steps += [ordered]@{ name = $name; status = 'PASSED'; durationSeconds = [Math]::Round($stepSw.Elapsed.TotalSeconds, 2) }
    Write-Host "PASSED: $name ($([Math]::Round($stepSw.Elapsed.TotalSeconds, 2))s)" -ForegroundColor Green
}

# 0. Ensure clean workspace state (no stale demo DBs).
Remove-Item (Join-Path $demosRoot 'Demo.ControlPlane.Web\controlplane.db*'),
            (Join-Path $demosRoot 'Demo.ControlPlane.Web\audit-anchor.json'),
            (Join-Path $demosRoot 'Demo.Crm.Web\crm*.db*'),
            (Join-Path $demosRoot 'Demo.Inventory.Web\inventory*.db*') -Force -ErrorAction SilentlyContinue

# 1. Package integrity recheck (read-only, NO repacking).
Run-Step 'Verify Package Integrity (9 SHA-256 hashes + lock files + 0 src/cross-demo refs)' {
    powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $demosRoot 'scripts\verify-package-integrity.ps1')
}

# 2. Framework solution build & tests.
Run-Step 'Build & Test Core Framework Solution (69 tests)' {
    dotnet test (Join-Path $root 'MultiTenantSaas.slnx') --nologo --logger 'trx;LogFileName=framework-all.trx' --results-directory $reportsDir
}

# 3. Restore ALL demo projects using --locked-mode (deterministic CI guarantee).
$demoProjects = @(
    'ConsumerConformanceTests\ConsumerConformanceTests.csproj',
    'Demo.ControlPlane.Web\Demo.ControlPlane.Web.csproj',
    'Demo.ControlPlane.Tests\Demo.ControlPlane.Tests.csproj',
    'Demo.Crm.Web\Demo.Crm.Web.csproj',
    'Demo.Crm.Tests\Demo.Crm.Tests.csproj',
    'Demo.Inventory.Web\Demo.Inventory.Web.csproj',
    'Demo.Inventory.Tests\Demo.Inventory.Tests.csproj'
)

Run-Step 'Restore All Demo Projects (--locked-mode)' {
    foreach ($p in $demoProjects) {
        dotnet restore (Join-Path $demosRoot $p) --locked-mode --nologo
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

# 4. Run all NuGet consumer test suites.
Run-Step 'Gate 2: NuGet Consumer Conformance Suite' {
    dotnet test (Join-Path $demosRoot 'ConsumerConformanceTests\ConsumerConformanceTests.csproj') --no-restore --nologo --logger 'trx;LogFileName=gate2-conformance.trx' --results-directory $reportsDir
}

Run-Step 'Gate 3: Demo.ControlPlane.Tests' {
    dotnet test (Join-Path $demosRoot 'Demo.ControlPlane.Tests\Demo.ControlPlane.Tests.csproj') --no-restore --nologo --logger 'trx;LogFileName=gate3-controlplane.trx' --results-directory $reportsDir
}

Run-Step 'Gate 4: Demo.Crm.Tests (PulseCRM)' {
    dotnet test (Join-Path $demosRoot 'Demo.Crm.Tests\Demo.Crm.Tests.csproj') --no-restore --nologo --logger 'trx;LogFileName=gate4-pulsecrm.trx' --results-directory $reportsDir
}

Run-Step 'Gate 5: Demo.Inventory.Tests (StockFlow)' {
    dotnet test (Join-Path $demosRoot 'Demo.Inventory.Tests\Demo.Inventory.Tests.csproj') --no-restore --nologo --logger 'trx;LogFileName=gate5-stockflow.trx' --results-directory $reportsDir
}

# 5. Live 3-process cross-application E2E verification.
if (-not $SkipE2E) {
    Run-Step 'Gate 6: Live 3-Process Cross-Application E2E (Scenarios A-E)' {
        powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $demosRoot 'scripts\verify-gate6-e2e.ps1')
    }
}

$sw.Stop()
$summary.completedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
$summary.totalDurationSeconds = [Math]::Round($sw.Elapsed.TotalSeconds, 2)
$summary.overallStatus = 'PASSED'

$jsonPath = Join-Path $reportsDir 'verify-all-summary.json'
$summary | ConvertTo-Json -Depth 6 | Set-Content -Path $jsonPath -Encoding UTF8
Write-Host ""
Write-Host "ALL VERIFICATION STEPS PASSED in $($summary.totalDurationSeconds)s!" -ForegroundColor Green
Write-Host "Summary report: $jsonPath"
