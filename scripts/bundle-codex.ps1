param(
    [string]$TargetVendorDir = (Join-Path $PSScriptRoot "..\vendor\codex"),
    [string]$SourceDir = "",
    [string]$ExpectedVersion = "0.177.4",
    [string]$ExpectedArchiveSha256 = "16e5d6075f1df947e1df994eef322f18b5fadba095ea61ad60b70d4553c8526a",
    [switch]$DownloadIfMissing
)

$ErrorActionPreference = "Stop"

function Resolve-CodexSource {
    if (-not [string]::IsNullOrWhiteSpace($SourceDir)) {
        if (-not (Test-Path (Join-Path $SourceDir "bin\codex.exe"))) {
            throw "Provided SourceDir '$SourceDir' does not contain bin\codex.exe."
        }
        return (Resolve-Path $SourceDir).Path
    }

    $scoopDir = Join-Path $env:USERPROFILE "scoop\apps\codex\$ExpectedVersion"
    if (Test-Path (Join-Path $scoopDir "bin\codex.exe")) {
        return $scoopDir
    }

    $scoopCurrent = Join-Path $env:USERPROFILE "scoop\apps\codex\current"
    if (Test-Path (Join-Path $scoopCurrent "codex-package.json")) {
        $pkg = Get-Content (Join-Path $scoopCurrent "codex-package.json") -Raw | ConvertFrom-Json
        if ($pkg.version -eq $ExpectedVersion -and (Test-Path (Join-Path $scoopCurrent "bin\codex.exe"))) {
            return $scoopCurrent
        }
    }

    $progFilesVendor = Join-Path $env:ProgramFiles "AI-HIDS\vendor\codex"
    if (Test-Path (Join-Path $progFilesVendor "bin\codex.exe")) {
        return $progFilesVendor
    }

    if (-not $DownloadIfMissing) {
        throw "Could not locate pinned Codex CLI v$ExpectedVersion locally. Pass -SourceDir or -DownloadIfMissing."
    }

    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("ai-hids-codex-dl-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tempRoot | Out-Null
    $archivePath = Join-Path $tempRoot "codex-package-x86_64-pc-windows-msvc.tar.gz"
    $extractPath = Join-Path $tempRoot "extracted"
    New-Item -ItemType Directory -Path $extractPath | Out-Null

    $url = "https://github.com/openai/codex/releases/download/rust-v$ExpectedVersion/codex-package-x86_64-pc-windows-msvc.tar.gz"
    Write-Host "Downloading pinned Codex CLI v$ExpectedVersion from $url ..."
    Invoke-WebRequest -Uri $url -OutFile $archivePath -UseBasicParsing

    $actualHash = (Get-FileHash -Path $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $ExpectedArchiveSha256.ToLowerInvariant()) {
        throw "Downloaded Codex archive SHA-256 mismatch! Expected $ExpectedArchiveSha256, got $actualHash"
    }

    tar -xzf $archivePath -C $extractPath
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to extract Codex archive."
    }

    if (-not (Test-Path (Join-Path $extractPath "bin\codex.exe"))) {
        $sub = Get-ChildItem $extractPath -Directory | Select-Object -First 1
        if ($sub -and (Test-Path (Join-Path $sub.FullName "bin\codex.exe"))) {
            return $sub.FullName
        }
        throw "Extracted archive does not contain bin\codex.exe."
    }
    return $extractPath
}

$resolvedSource = Resolve-CodexSource
Write-Host "Staging Codex CLI v$ExpectedVersion from '$resolvedSource' to '$TargetVendorDir'..."

$pkgJsonPath = Join-Path $resolvedSource "codex-package.json"
if (Test-Path $pkgJsonPath) {
    $pkgMeta = Get-Content $pkgJsonPath -Raw | ConvertFrom-Json
    if ($pkgMeta.version -ne $ExpectedVersion) {
        throw "Version mismatch in codex-package.json: expected '$ExpectedVersion', found '$($pkgMeta.version)'."
    }
}

$stagingDir = "$TargetVendorDir.staging-$([Guid]::NewGuid().ToString('N'))"
if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }
New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null

$itemsToCopy = @("bin", "codex-path", "codex-resources", "codex-package.json")
foreach ($item in $itemsToCopy) {
    $srcItem = Join-Path $resolvedSource $item
    if (Test-Path $srcItem) {
        Copy-Item -Path $srcItem -Destination (Join-Path $stagingDir $item) -Recurse -Force
    }
}

$codexExe = Join-Path $stagingDir "bin\codex.exe"
if (-not (Test-Path $codexExe)) {
    throw "Staging failed: bin\codex.exe is missing."
}

$verOutput = & $codexExe --version 2>&1
if ($LASTEXITCODE -ne 0 -or ($verOutput -notmatch [regex]::Escape($ExpectedVersion))) {
    throw "Codex binary version check failed: '$verOutput' (expected $ExpectedVersion)."
}

$resolvedStaging = [System.IO.Path]::GetFullPath($stagingDir).TrimEnd('\', '/') + '\'

# Compute SHA-256 manifest of all bundled files
$filesMap = [ordered]@{}
$allFiles = Get-ChildItem -Path $resolvedStaging -File -Recurse | Sort-Object FullName
foreach ($f in $allFiles) {
    $rel = $f.FullName.Substring($resolvedStaging.Length)
    $hash = (Get-FileHash -Path $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $filesMap[$rel] = $hash
}

$manifest = [ordered]@{
    schema_version = 1
    codex_version  = $ExpectedVersion
    target         = "x86_64-pc-windows-msvc"
    entrypoint     = "bin\codex.exe"
    files          = $filesMap
}

$manifestJson = $manifest | ConvertTo-Json -Depth 4
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $stagingDir "vendor-manifest.json"), $manifestJson + "`n", $utf8NoBom)

if (Test-Path $TargetVendorDir) {
    Remove-Item $TargetVendorDir -Recurse -Force
}
$parent = Split-Path $TargetVendorDir -Parent
if (-not (Test-Path $parent)) {
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
}
Move-Item -Path $stagingDir -Destination $TargetVendorDir

Write-Host "Bundled Codex CLI v$ExpectedVersion ($($filesMap.Count) files verified) into '$TargetVendorDir'."
