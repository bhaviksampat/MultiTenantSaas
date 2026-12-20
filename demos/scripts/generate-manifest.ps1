Add-Type -AssemblyName System.IO.Compression.FileSystem

$ErrorActionPreference = 'Stop'
$root = 'C:\Projects\MultiTenantSaas'
$feed = Join-Path $root 'demos\local-feed'
$manifestPath = Join-Path $feed 'package-manifest.json'

# Capture source provenance
$commitSha = 'untracked-local-tree'
if (Test-Path (Join-Path $root '.git')) {
    $gitResult = git -C $root rev-parse HEAD 2>$null
    if ($LASTEXITCODE -eq 0 -and $gitResult) { $commitSha = $gitResult.Trim() }
}

$packages = Get-ChildItem -Path $feed -Filter '*.nupkg' | Sort-Object Name
if ($packages.Count -ne 9) {
    throw "Gate 1 FAILED: Expected 9 .nupkg files in $feed, found $($packages.Count)."
}

$entries = @()
foreach ($pkg in $packages) {
    $hash = (Get-FileHash -Path $pkg.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $zip = [System.IO.Compression.ZipFile]::OpenRead($pkg.FullName)
    try {
        $nuspecEntry = $zip.Entries | Where-Object { $_.FullName -like '*.nuspec' } | Select-Object -First 1
        if (-not $nuspecEntry) { throw "Missing .nuspec in $($pkg.Name)" }

        $reader = New-Object System.IO.StreamReader($nuspecEntry.Open())
        try { [xml]$nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }

        $metadata = $nuspec.package.metadata
        $deps = @()
        $tfms = @()
        foreach ($group in $metadata.dependencies.group) {
            if ($group.targetFramework) { $tfms += [string]$group.targetFramework }
            foreach ($dep in $group.dependency) {
                if ($dep.id) {
                    $deps += [ordered]@{
                        id = [string]$dep.id
                        version = [string]$dep.version
                        targetFramework = [string]$group.targetFramework
                    }
                }
            }
        }

        $libTfms = $zip.Entries |
            Where-Object { $_.FullName -match '^lib/([^/]+)/.+\.dll$' } |
            ForEach-Object { $Matches[1] } |
            Select-Object -Unique

        $analyzerDlls = @($zip.Entries |
            Where-Object { $_.FullName -match '^analyzers/dotnet/cs/.+\.dll$' } |
            ForEach-Object { $_.FullName })

        if ($metadata.id -eq 'MultiTenantSaas.Analyzers' -and $analyzerDlls.Count -eq 0) {
            throw "Gate 1 FAILED: MultiTenantSaas.Analyzers package is missing analyzers/dotnet/cs/*.dll!"
        }

        $entries += [ordered]@{
            id = [string]$metadata.id
            version = [string]$metadata.version
            fileName = $pkg.Name
            sizeBytes = $pkg.Length
            sha256 = $hash
            sourceCommitSha = $commitSha
            targetFrameworks = @($libTfms + $tfms | Select-Object -Unique)
            dependencies = $deps
            analyzerAssets = $analyzerDlls
            analyzerCompatibility = if ($analyzerDlls.Count -gt 0) { 'netstandard2.0 / Roslyn 4.14+' } else { 'n/a' }
        }
    }
    finally {
        $zip.Dispose()
    }
}

# Verify ZERO ProjectReferences pointing to src/ anywhere under demos/
$demoCsprojs = Get-ChildItem -Path (Join-Path $root 'demos') -Filter '*.csproj' -Recurse -ErrorAction SilentlyContinue
foreach ($csproj in $demoCsprojs) {
    $content = Get-Content -Path $csproj.FullName -Raw
    if ($content -match '<ProjectReference[^>]*\\src\\' -or $content -match '<ProjectReference[^>]*/src/') {
        throw "Gate 1 FAILED: Forbidden ProjectReference to src/ found in $($csproj.FullName)"
    }
}

$manifest = [ordered]@{
    generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
    feedVersion = '1.0.2-demo.1'
    sourceCommitSha = $commitSha
    packageCount = $entries.Count
    srcProjectReferencesInDemos = 0
    packages = $entries
}

$manifest | ConvertTo-Json -Depth 8 | Set-Content -Path $manifestPath -Encoding UTF8
Write-Output "Gate 1 PASSED: Generated $manifestPath with $($entries.Count) verified packages."
