param(
    [string]$OutputDir = (Join-Path $PSScriptRoot "..\dist\AI-HIDS"),
    [string]$CodexSourceDir = "",
    [switch]$SkipTests,
    [switch]$DownloadCodexIfMissing
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$dotnetExe = "dotnet"
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $scoopDotnet = Join-Path $env:USERPROFILE "scoop\apps\dotnet-sdk\current\dotnet.exe"
    if (Test-Path $scoopDotnet) {
        $dotnetExe = $scoopDotnet
    } else {
        throw "dotnet SDK not found in PATH or scoop."
    }
}

if (-not $SkipTests) {
    Write-Host "Running test suite..."
    & $dotnetExe test (Join-Path $repoRoot "AI-HIDS.slnx") -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "Tests failed with exit code $LASTEXITCODE."
    }
}

$stagingOut = "$OutputDir.staging-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $stagingOut -Force | Out-Null

Write-Host "Publishing self-contained win-x64 binaries (AiHids.Cli + AiHids.Tray)..."
& $dotnetExe publish (Join-Path $repoRoot "src\AiHids.Cli\AiHids.Cli.csproj") `
    -c Release -r win-x64 --self-contained true -o $stagingOut
if ($LASTEXITCODE -ne 0) { throw "CLI publish failed." }

& $dotnetExe publish (Join-Path $repoRoot "src\AiHids.Tray\AiHids.Tray.csproj") `
    -c Release -r win-x64 --self-contained true -o $stagingOut
if ($LASTEXITCODE -ne 0) { throw "Tray publish failed." }

# Remove PDB files from production bundle
Get-ChildItem -Path $stagingOut -Filter "*.pdb" -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

# Bundle pinned Codex CLI inside dist/AI-HIDS/vendor/codex
$bundleScript = Join-Path $PSScriptRoot "bundle-codex.ps1"
$vendorOut = Join-Path $stagingOut "vendor\codex"
$bundleArgs = @{
    TargetVendorDir = $vendorOut
}
if (-not [string]::IsNullOrWhiteSpace($CodexSourceDir)) {
    $bundleArgs["SourceDir"] = $CodexSourceDir
}
if ($DownloadCodexIfMissing) {
    $bundleArgs["DownloadIfMissing"] = $true
}
& $bundleScript @bundleArgs

# Include helper installer wrapper script
$installWrapper = @'
param(
    [string]$AppDir = "$env:ProgramFiles\AI-HIDS",
    [string]$DataDir = "$env:ProgramData\AI-HIDS",
    [string]$CodexUser = "$env:USERDOMAIN\$env:USERNAME",
    [ValidateSet("LocalService", "System")]
    [string]$CollectorAccount = "LocalService",
    [switch]$EnableTrayAutostart
)

$ErrorActionPreference = "Stop"
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    throw "Instalace AI-HIDS vyžaduje spuštění jako Správce (Administrator)."
}

$exe = Join-Path $PSScriptRoot "ai-hids.exe"
$argsList = @(
    "install",
    "--source-dir", $PSScriptRoot,
    "--app-dir", $AppDir,
    "--data-dir", $DataDir,
    "--user", $CodexUser,
    "--collector-account", $CollectorAccount
)
if ($EnableTrayAutostart) {
    $argsList += "--enable-tray-autostart"
}

& $exe @argsList
exit $LASTEXITCODE
'@
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $stagingOut "install-ai-hids.ps1"), $installWrapper + "`n", $utf8NoBom)

if (Test-Path $OutputDir) {
    Remove-Item $OutputDir -Recurse -Force
}
$parent = Split-Path $OutputDir -Parent
if (-not (Test-Path $parent)) {
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
}
Move-Item -Path $stagingOut -Destination $OutputDir

Write-Host "Release bundle ready at '$OutputDir'."
