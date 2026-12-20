param(
    [switch]$NoBuild,
    [int]$ReadyTimeoutSeconds = 30
)

$ErrorActionPreference = 'Stop'
$demosRoot = $PSScriptRoot

# 1. Check port conflicts before launching anything.
$ports = @(5100, 5200, 5300)
foreach ($port in $ports) {
    $listener = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue
    if ($listener) {
        throw "Port $port is already in use by PID $($listener[0].OwningProcess). Stop it before running start-demos.ps1."
    }
}

# 2. Generate ONE ephemeral CSPRNG shared HMAC secret for service-to-service calls.
#    Each application still generates its own independent CSPRNG HS256 JWT signing key at startup.
$hmacBytes = New-Object byte[] 32
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$rng.GetBytes($hmacBytes)
$rng.Dispose()
$sharedHmacSecret = [Convert]::ToBase64String($hmacBytes)

$apps = @(
    @{
        Name = 'Demo.ControlPlane.Web'
        Project = Join-Path $demosRoot 'Demo.ControlPlane.Web\Demo.ControlPlane.Web.csproj'
        Url = 'http://localhost:5100'
        Env = @{
            ASPNETCORE_ENVIRONMENT = 'Development'
            'ControlPlane__WebhookSecret' = $sharedHmacSecret
            'ControlPlane__WebhookTargets__0' = 'http://localhost:5200/internal/tenant-events/invalidate'
            'ControlPlane__WebhookTargets__1' = 'http://localhost:5300/internal/tenant-events/invalidate'
        }
    },
    @{
        Name = 'Demo.Crm.Web (PulseCRM)'
        Project = Join-Path $demosRoot 'Demo.Crm.Web\Demo.Crm.Web.csproj'
        Url = 'http://localhost:5200'
        Env = @{
            ASPNETCORE_ENVIRONMENT = 'Development'
            'Crm__WebhookSecret' = $sharedHmacSecret
            'Crm__ControlPlaneBaseUrl' = 'http://localhost:5100'
            'Crm__StrictAuthoritativeStateCheck' = 'true'
        }
    },
    @{
        Name = 'Demo.Inventory.Web (StockFlow)'
        Project = Join-Path $demosRoot 'Demo.Inventory.Web\Demo.Inventory.Web.csproj'
        Url = 'http://localhost:5300'
        Env = @{
            ASPNETCORE_ENVIRONMENT = 'Development'
            'Inventory__WebhookSecret' = $sharedHmacSecret
            'Inventory__ControlPlaneBaseUrl' = 'http://localhost:5100'
            'Inventory__StrictAuthoritativeStateCheck' = 'true'
        }
    }
)

$processes = @()
try {
    foreach ($app in $apps) {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = 'dotnet'
        $buildFlag = if ($NoBuild) { '--no-build' } else { '' }
        $psi.Arguments = "run --project `"$($app.Project)`" $buildFlag --urls $($app.Url)"
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        foreach ($kv in $app.Env.GetEnumerator()) {
            $psi.Environment[$kv.Key] = $kv.Value
        }

        $proc = [System.Diagnostics.Process]::Start($psi)
        if (-not $proc) { throw "Failed to start $($app.Name)." }
        $processes += @{ Name = $app.Name; Url = $app.Url; Process = $proc }
        Write-Host "Started $($app.Name) (PID $($proc.Id)) -> $($app.Url)" -ForegroundColor Cyan
    }

    # 3. Wait for readiness on all three processes.
    $deadline = (Get-Date).AddSeconds($ReadyTimeoutSeconds)
    foreach ($entry in $processes) {
        $ready = $false
        while ((Get-Date) -lt $deadline) {
            if ($entry.Process.HasExited) {
                throw "$($entry.Name) exited prematurely with code $($entry.Process.ExitCode)."
            }

            try {
                $resp = Invoke-RestMethod -Uri "$($entry.Url)/health" -TimeoutSec 2
                if ($resp.status -eq 'ok') { $ready = $true; break }
            }
            catch {
                Start-Sleep -Milliseconds 400
            }
        }

        if (-not $ready) {
            throw "Timed out waiting for $($entry.Name) readiness at $($entry.Url)/health."
        }

        Write-Host "READY: $($entry.Name) -> $($entry.Url)" -ForegroundColor Green
    }

    Write-Host ""
    Write-Host "All 3 independent MultiTenantSaas NuGet consumer apps are running:" -ForegroundColor Green
    Write-Host "  Control Plane : http://localhost:5100"
    Write-Host "  PulseCRM      : http://localhost:5200"
    Write-Host "  StockFlow     : http://localhost:5300"
    Write-Host "Press Ctrl+C to gracefully stop all 3 processes."

    while ($true) {
        Start-Sleep -Seconds 2
        foreach ($entry in $processes) {
            if ($entry.Process.HasExited) {
                throw "$($entry.Name) stopped unexpectedly (exit code $($entry.Process.ExitCode))."
            }
        }
    }
}
finally {
    Write-Host "Stopping all demo processes..." -ForegroundColor Yellow
    foreach ($entry in $processes) {
        try {
            if ($entry.Process -and -not $entry.Process.HasExited) {
                Stop-Process -Id $entry.Process.Id -Force -ErrorAction SilentlyContinue
            }
        }
        catch { }
    }
}
