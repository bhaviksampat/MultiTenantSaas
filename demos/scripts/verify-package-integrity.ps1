Add-Type -AssemblyName System.IO.Compression.FileSystem
$ErrorActionPreference = 'Stop'

$root = 'C:\Projects\MultiTenantSaas'
$demosRoot = Join-Path $root 'demos'
$feed = Join-Path $demosRoot 'local-feed'
$manifestPath = Join-Path $feed 'package-manifest.json'

if (-not (Test-Path $manifestPath)) {
    throw "Missing Gate 1 manifest: $manifestPath"
}

$manifest = Get-Content -Path $manifestPath -Raw | ConvertFrom-Json
if ($manifest.packageCount -ne 9) {
    throw "Expected 9 packages in manifest, found $($manifest.packageCount)."
}

# 1. Verify EVERY .nupkg SHA-256 hash matches Gate 1 manifest (NO repacking!).
foreach ($expected in $manifest.packages) {
    $pkgPath = Join-Path $feed $expected.fileName
    if (-not (Test-Path $pkgPath)) {
        throw "Missing package file: $pkgPath"
    }

    $actualHash = (Get-FileHash -Path $pkgPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expected.sha256) {
        throw "SHA-256 MISMATCH for $($expected.fileName)! Expected $($expected.sha256), actual $actualHash."
    }

    if ($expected.version -ne '1.0.2-demo.1') {
        throw "Unexpected version for $($expected.id): $($expected.version)."
    }

    if ($expected.id -eq 'MultiTenantSaas.Analyzers') {
        $zip = [System.IO.Compression.ZipFile]::OpenRead($pkgPath)
        try {
            $hasAnalyzer = @($zip.Entries | Where-Object { $_.FullName -like 'analyzers/dotnet/cs/*.dll' }).Count -gt 0
            if (-not $hasAnalyzer) { throw "Analyzer DLL missing in $($expected.fileName)!" }
        }
        finally { $zip.Dispose() }
    }
}

# 2. Verify packages.lock.json exists for every demo project.
$csprojs = Get-ChildItem -Path $demosRoot -Filter '*.csproj' -Recurse
foreach ($csproj in $csprojs) {
    $lockFile = Join-Path $csproj.DirectoryName 'packages.lock.json'
    if (-not (Test-Path $lockFile)) {
        throw "Missing packages.lock.json for $($csproj.FullName)."
    }

    $xml = Get-Content -Path $csproj.FullName -Raw
    # Zero src/ references
    if ($xml -match '<ProjectReference[^>]*[\\/]src[\\/]') {
        throw "Forbidden src/ ProjectReference in $($csproj.FullName)."
    }

    # Zero cross-demo ProjectReferences (only *.Tests may reference its own *.Web!)
    $refs = [regex]::Matches($xml, '<ProjectReference\s+Include="([^"]+)"')
    foreach ($m in $refs) {
        $refPath = $m.Groups[1].Value
        $projName = $csproj.BaseName
        $isAllowedSelfTest = ($projName -eq 'Demo.ControlPlane.Tests' -and $refPath -like '*Demo.ControlPlane.Web.csproj') -or
                             ($projName -eq 'Demo.Crm.Tests' -and $refPath -like '*Demo.Crm.Web.csproj') -or
                             ($projName -eq 'Demo.Inventory.Tests' -and $refPath -like '*Demo.Inventory.Web.csproj')
        if (-not $isAllowedSelfTest) {
            throw "Forbidden cross-demo ProjectReference '$refPath' in $($csproj.FullName)."
        }
    }
}

Write-Output "PACKAGE INTEGRITY RECHECK PASSED: 9/9 SHA-256 hashes match Gate 1, $($csprojs.Count) lock files verified, 0 src/ refs, 0 cross-demo refs."
