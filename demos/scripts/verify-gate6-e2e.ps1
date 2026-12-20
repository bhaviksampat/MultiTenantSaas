$ErrorActionPreference = 'Stop'
$root = 'C:\Projects\MultiTenantSaas'
$demosRoot = Join-Path $root 'demos'
$reportPath = Join-Path $demosRoot 'artifacts\reports\gate6-cross-process-e2e.log'

$log = New-Object System.Collections.Generic.List[string]
function Log([string]$msg) {
    $line = "[{0:O}] {1}" -f [DateTimeOffset]::UtcNow, $msg
    Write-Host $line
    $log.Add($line)
}

function Assert-Eq($actual, $expected, [string]$label) {
    if ($actual -ne $expected) {
        throw "ASSERT FAILED ($label): expected '$expected', actual '$actual'."
    }
    Log "PASS: $label ($actual)"
}

function New-HmacHeaders([byte[]]$key, [string]$method, [string]$path, [byte[]]$bodyBytes, [string]$nonce = '') {
    $ts = [DateTimeOffset]::UtcNow.ToUniversalTime().ToString('O')
    if (-not $nonce) { $nonce = [Guid]::NewGuid().ToString('N') }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $bodyHex = ([BitConverter]::ToString($sha.ComputeHash($bodyBytes)) -replace '-', '').ToLowerInvariant()
    $canonical = "$($method.ToUpperInvariant())`n$path`n$ts`n$nonce`n$bodyHex"
    $hmac = New-Object System.Security.Cryptography.HMACSHA256 (,$key)
    $sig = ([BitConverter]::ToString($hmac.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($canonical))) -replace '-', '').ToLowerInvariant()
    return @{
        'X-MT-Timestamp' = $ts
        'X-MT-Nonce' = $nonce
        'X-MT-Signature' = $sig
    }
}

function Get-HttpStatus([string]$method, [string]$url, [hashtable]$headers, [string]$body = $null) {
    try {
        $params = @{ Uri = $url; Method = $method; Headers = $headers; UseBasicParsing = $true; TimeoutSec = 10 }
        if (-not [string]::IsNullOrEmpty($body)) {
            $params.ContentType = 'application/json'
            $params.Body = $body
        }
        $r = Invoke-WebRequest @params
        return @{ Status = [int]$r.StatusCode; Content = $r.Content }
    }
    catch {
        if ($_.Exception.Response) {
            $status = [int]$_.Exception.Response.StatusCode
            $sr = New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream())
            $txt = $sr.ReadToEnd()
            return @{ Status = $status; Content = $txt }
        }
        throw
    }
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("mt-gate6-e2e-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

$hmacBytes = New-Object byte[] 32
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$rng.GetBytes($hmacBytes)
$rng.Dispose()
$sharedSecret = [Convert]::ToBase64String($hmacBytes)
$sharedSecretBytes = [System.Text.Encoding]::UTF8.GetBytes($sharedSecret)

$cpDb = Join-Path $tempDir 'controlplane.db'
$cpAnchor = Join-Path $tempDir 'audit-anchor.json'
$crmDirDb = Join-Path $tempDir 'crm-dir.db'
$crmDb = Join-Path $tempDir 'crm.db'
$invPlatDb = Join-Path $tempDir 'inv-plat.db'
$invDb = Join-Path $tempDir 'inv.db'

$cpUrl = 'http://127.0.0.1:5100'
$crmUrl = 'http://127.0.0.1:5200'
$invUrl = 'http://127.0.0.1:5300'
$acmeId = '01950000-0000-7000-8000-000000000001'

function Start-DemoStack {
    $specs = @(
        @{
            Name = 'ControlPlane'
            Csproj = Join-Path $demosRoot 'Demo.ControlPlane.Web\Demo.ControlPlane.Web.csproj'
            Url = $cpUrl
            Env = @{
                ASPNETCORE_ENVIRONMENT = 'Development'
                'ControlPlane__DatabasePath' = $cpDb
                'ControlPlane__AnchorFilePath' = $cpAnchor
                'ControlPlane__WebhookSecret' = $sharedSecret
                'ControlPlane__WebhookTargets__0' = "$crmUrl/internal/tenant-events/invalidate"
                'ControlPlane__WebhookTargets__1' = "$invUrl/internal/tenant-events/invalidate"
            }
        },
        @{
            Name = 'PulseCRM'
            Csproj = Join-Path $demosRoot 'Demo.Crm.Web\Demo.Crm.Web.csproj'
            Url = $crmUrl
            Env = @{
                ASPNETCORE_ENVIRONMENT = 'Development'
                'Crm__DirectoryDatabasePath' = $crmDirDb
                'Crm__DatabasePath' = $crmDb
                'Crm__WebhookSecret' = $sharedSecret
                'Crm__ControlPlaneBaseUrl' = $cpUrl
                'Crm__StrictAuthoritativeStateCheck' = 'true'
            }
        },
        @{
            Name = 'StockFlow'
            Csproj = Join-Path $demosRoot 'Demo.Inventory.Web\Demo.Inventory.Web.csproj'
            Url = $invUrl
            Env = @{
                ASPNETCORE_ENVIRONMENT = 'Development'
                'Inventory__PlatformDatabasePath' = $invPlatDb
                'Inventory__DatabasePath' = $invDb
                'Inventory__WebhookSecret' = $sharedSecret
                'Inventory__ControlPlaneBaseUrl' = $cpUrl
                'Inventory__StrictAuthoritativeStateCheck' = 'true'
            }
        }
    )

    $procs = @()
    foreach ($s in $specs) {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = 'dotnet'
        $psi.Arguments = "run --project `"$($s.Csproj)`" --no-build --urls $($s.Url)"
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        foreach ($kv in $s.Env.GetEnumerator()) { $psi.Environment[$kv.Key] = $kv.Value }
        $p = [System.Diagnostics.Process]::Start($psi)
        $procs += @{ Name = $s.Name; Url = $s.Url; Proc = $p }
    }

    $deadline = (Get-Date).AddSeconds(30)
    foreach ($p in $procs) {
        $ok = $false
        while ((Get-Date) -lt $deadline) {
            if ($p.Proc.HasExited) { throw "$($p.Name) exited with code $($p.Proc.ExitCode)." }
            try {
                $h = Invoke-RestMethod -Uri "$($p.Url)/health" -TimeoutSec 2
                if ($h.status -eq 'ok') { $ok = $true; break }
            } catch { Start-Sleep -Milliseconds 300 }
        }
        if (-not $ok) { throw "Timed out waiting for $($p.Name)." }
        Log "READY: $($p.Name) at $($p.Url) (PID $($p.Proc.Id))"
    }
    return $procs
}

function Stop-DemoStack($procs) {
    foreach ($p in $procs) {
        try { if ($p.Proc -and -not $p.Proc.HasExited) { Stop-Process -Id $p.Proc.Id -Force } } catch { }
    }
    Start-Sleep -Milliseconds 600
}

$stack = @()
try {
    $stack = Start-DemoStack

    $cpTok = (Invoke-RestMethod "$cpUrl/demo/auth/token" -Method Post -ContentType 'application/json' -Body '{"persona":"control-plane-admin"}').token
    $crmAcmeTok = (Invoke-RestMethod "$crmUrl/demo/auth/token" -Method Post -ContentType 'application/json' -Body '{"persona":"alice@acme"}').token
    $crmMayaAcmeTok = (Invoke-RestMethod "$crmUrl/demo/auth/token" -Method Post -ContentType 'application/json' -Body '{"persona":"maya@acme"}').token
    $crmNsTok = (Invoke-RestMethod "$crmUrl/demo/auth/token" -Method Post -ContentType 'application/json' -Body '{"persona":"bob@northstar"}').token
    $invAcmeTok = (Invoke-RestMethod "$invUrl/demo/auth/token" -Method Post -ContentType 'application/json' -Body '{"persona":"alice@acme"}').token
    $invNsTok = (Invoke-RestMethod "$invUrl/demo/auth/token" -Method Post -ContentType 'application/json' -Body '{"persona":"bob@northstar"}').token

    # Scenario A — Real Control Plane -> Outbox -> HMAC Webhook -> PulseCRM & StockFlow ReadOnly!
    Log "--- Scenario A: Real Cross-Process Lifecycle Sync (Active -> ReadOnly) ---"
    $crmCreate = Get-HttpStatus 'POST' "$crmUrl/api/accounts" @{ Authorization = "Bearer $crmAcmeTok" } '{"name":"Gate6 Created","industry":"SaaS","annualRevenue":120000}'
    Assert-Eq $crmCreate.Status 201 'CRM allows write while Acme is Active (v1)'

    $cpToRo = Get-HttpStatus 'POST' "$cpUrl/platform/tenants/$acmeId/status" @{ Authorization = "Bearer $cpTok" } '{"targetStatus":"ReadOnly","expectedVersion":1,"reason":"Gate6 ReadOnly sync"}'
    Assert-Eq $cpToRo.Status 200 'ControlPlane transitioned acme-corp Active -> ReadOnly (v2)'

    $deliveredCount = 0
    for ($i = 0; $i -lt 10; $i++) {
        $null = Invoke-RestMethod "$cpUrl/platform/outbox/process-now" -Method Post -Headers @{ Authorization = "Bearer $cpTok" }
        Start-Sleep -Milliseconds 300
        $outbox = Invoke-RestMethod "$cpUrl/platform/outbox" -Headers @{ Authorization = "Bearer $cpTok" }
        $deliveredCount = @($outbox | Where-Object { $_.status -eq 'Delivered' }).Count
        if ($deliveredCount -ge 2) { break }
    }
    Assert-Eq $deliveredCount 2 'Both CRM and StockFlow received HMAC-signed invalidation webhook (Delivered)'

    $crmWriteRo = Get-HttpStatus 'POST' "$crmUrl/api/accounts" @{ Authorization = "Bearer $crmAcmeTok" } '{"name":"RoBlocked","industry":"IT","annualRevenue":1}'
    Assert-Eq $crmWriteRo.Status 403 'CRM rejects write after ReadOnly webhook sync (403)'
    $invWriteRo = Get-HttpStatus 'POST' "$invUrl/api/products/bulk-restock" @{ Authorization = "Bearer $invAcmeTok" } '{"delta":5}'
    Assert-Eq $invWriteRo.Status 403 'StockFlow rejects bulk restock after ReadOnly webhook sync (403)'

    # Reactivate back to Active (v3) & deliver webhooks.
    $cpToActive = Get-HttpStatus 'POST' "$cpUrl/platform/tenants/$acmeId/status" @{ Authorization = "Bearer $cpTok" } '{"targetStatus":"Active","expectedVersion":2,"reason":"Restore Active for outage test"}'
    Assert-Eq $cpToActive.Status 200 'ControlPlane transitioned acme-corp ReadOnly -> Active (v3)'
    $null = Invoke-RestMethod "$cpUrl/platform/outbox/process-now" -Method Post -Headers @{ Authorization = "Bearer $cpTok" }
    Start-Sleep -Milliseconds 300

    # Scenario B — Webhook outage + Suspend -> Authoritative check blocks BOTH CRM write & StockFlow queued job!
    Log "--- Scenario B: Real Webhook Outage (Fail Closed Across 3 Processes) ---"
    $idemKey = 'gate6-e2e-suspend-job'
    $enq = Get-HttpStatus 'POST' "$invUrl/api/jobs/restock" @{ Authorization = "Bearer $invAcmeTok" } "{`"sku`":`"ACME-100`",`"delta`":50,`"idempotencyKey`":`"$idemKey`"}"
    Assert-Eq $enq.Status 201 'StockFlow durably enqueued restock job while Active (v3)'

    $null = Invoke-RestMethod "$cpUrl/platform/controls" -Method Post -Headers @{ Authorization = "Bearer $cpTok" } -ContentType 'application/json' -Body '{"disableWebhookDelivery":true}'
    $suspCp = Get-HttpStatus 'POST' "$cpUrl/platform/tenants/$acmeId/status" @{ Authorization = "Bearer $cpTok" } '{"targetStatus":"Suspended","expectedVersion":3,"reason":"Emergency suspension during outage"}'
    Assert-Eq $suspCp.Status 200 'ControlPlane suspended acme-corp (v4) with webhooks DISABLED'

    $crmSuspWrite = Get-HttpStatus 'POST' "$crmUrl/api/accounts" @{ Authorization = "Bearer $crmAcmeTok" } '{"name":"MustNotExist","industry":"IT","annualRevenue":9}'
    Assert-Eq $crmSuspWrite.Status 423 'CRM rejects write via live authoritative ControlPlane check (423 Locked)'

    $procRes = Invoke-RestMethod "$invUrl/api/jobs/process-pending" -Method Post -Headers @{ Authorization = "Bearer $invAcmeTok" }
    $jobStatus = ($procRes | Where-Object { $_.idempotencyKey -eq $idemKey }).status
    Assert-Eq $jobStatus 'SkippedSuspended' 'StockFlow rejects queued job via live authoritative check (SkippedSuspended)'

    # Scenario C — Webhook replay rejection across BOTH real processes!
    Log "--- Scenario C: Webhook Replay Rejection ---"
    $replayPayload = "{`"tenantId`":`"$acmeId`",`"slug`":`"acme-corp`",`"status`":`"Suspended`",`"metadataVersion`":4}"
    $replayBytes = [System.Text.Encoding]::UTF8.GetBytes($replayPayload)
    $crmNonce = [Guid]::NewGuid().ToString('N')
    $crmWhH = New-HmacHeaders $sharedSecretBytes 'POST' '/internal/tenant-events/invalidate' $replayBytes $crmNonce
    Assert-Eq (Get-HttpStatus 'POST' "$crmUrl/internal/tenant-events/invalidate" $crmWhH $replayPayload).Status 200 'CRM accepts 1st signed webhook'
    Assert-Eq (Get-HttpStatus 'POST' "$crmUrl/internal/tenant-events/invalidate" $crmWhH $replayPayload).Status 401 'CRM rejects replayed nonce (401)'

    $invNonce = [Guid]::NewGuid().ToString('N')
    $invWhH = New-HmacHeaders $sharedSecretBytes 'POST' '/internal/tenant-events/invalidate' $replayBytes $invNonce
    Assert-Eq (Get-HttpStatus 'POST' "$invUrl/internal/tenant-events/invalidate" $invWhH $replayPayload).Status 200 'StockFlow accepts 1st signed webhook'
    Assert-Eq (Get-HttpStatus 'POST' "$invUrl/internal/tenant-events/invalidate" $invWhH $replayPayload).Status 401 'StockFlow rejects replayed nonce (401)'

    # Scenario D — Cross-tenant isolation!
    Log "--- Scenario D: Cross-Tenant Isolation ---"
    $nsCrm = (Invoke-RestMethod "$crmUrl/api/accounts" -Headers @{ Authorization = "Bearer $crmNsTok" }) | ConvertTo-Json
    if ($nsCrm -match 'Gate6 Created' -or $nsCrm -match 'MustNotExist' -or $nsCrm -match 'Globex Industrial') { throw 'LEAK: Northstar saw Acme CRM data!' }
    Log 'PASS: Northstar CRM sees zero Acme data'

    $nsInv = (Invoke-RestMethod "$invUrl/api/products" -Headers @{ Authorization = "Bearer $invNsTok" }) | ConvertTo-Json
    if ($nsInv -match 'ACME-100') { throw 'LEAK: Northstar saw Acme Inventory data!' }
    Log 'PASS: Northstar Inventory sees zero Acme data'

    $crmMayaNsTok = (Invoke-RestMethod "$crmUrl/demo/auth/token" -Method Post -ContentType 'application/json' -Body '{"persona":"maya@northstar"}').token
    $mayaSpoof = Get-HttpStatus 'GET' "$crmUrl/api/accounts" @{ Authorization = "Bearer $crmMayaNsTok"; 'X-Tenant-Id' = 'acme-corp' }
    Assert-Eq $mayaSpoof.Status 403 'Multi-tenant user header spoof rejected (403)'

    # Scenario E — Full 3-process restart & persistence!
    Log "--- Scenario E: Full 3-Process Restart & Recovery ---"
    Stop-DemoStack $stack
    $stack = Start-DemoStack

    $cpTok2 = (Invoke-RestMethod "$cpUrl/demo/auth/token" -Method Post -ContentType 'application/json' -Body '{"persona":"control-plane-admin"}').token
    $invAcmeTok2 = (Invoke-RestMethod "$invUrl/demo/auth/token" -Method Post -ContentType 'application/json' -Body '{"persona":"alice@acme"}').token

    $cpAcme2 = (Invoke-RestMethod "$cpUrl/platform/tenants" -Headers @{ Authorization = "Bearer $cpTok2" }) | Where-Object { $_.slug -eq 'acme-corp' }
    Assert-Eq $cpAcme2.status 'Suspended' 'ControlPlane Suspended state survived full restart'

    $verify = Invoke-RestMethod "$cpUrl/platform/audit/verify" -Headers @{ Authorization = "Bearer $cpTok2" }
    Assert-Eq $verify.isValid $true 'ControlPlane audit chain INTACT across full restart'

    # Re-activate Acme briefly? No — check durable idempotency table survives directly via active tenant or verify Suspended blocks enqueue!
    Assert-Eq (Get-HttpStatus 'POST' "$invUrl/api/jobs/restock" @{ Authorization = "Bearer $invAcmeTok2" } "{`"sku`":`"ACME-100`",`"delta`":50,`"idempotencyKey`":`"$idemKey`"}").Status 423 'StockFlow still blocks Suspended Acme after restart (423)'

    Log "ALL GATE 6 CROSS-PROCESS SCENARIOS PASSED (A, B, C, D, E)!"
}
finally {
    Stop-DemoStack $stack
    try { Remove-Item $tempDir -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    $log | Set-Content -Path $reportPath -Encoding UTF8
    Write-Host "Saved E2E transcript -> $reportPath"
}
