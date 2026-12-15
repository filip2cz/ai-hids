<#
.SYNOPSIS
    Runs installed Codex CLI analysis against existing snapshot files in output/.

.DESCRIPTION
    Collects all existing snapshot files from the output directory, combines their
    manifest with the instructions in prompt.txt, and invokes `codex exec`
    non-interactively in danger-full-access mode so the AI can inspect large exports
    (including streaming JSONL registry dumps) and trigger Show-AlertPopup.ps1 if
    malware is detected.

.NOTES
    Assumes execution with Administrator privileges.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter()]
    [string]$OutputDir,

    [Parameter()]
    [string]$PromptFile,

    [Parameter()]
    [string]$CodexPath,

    [Parameter()]
    [string]$Model,

    [Parameter()]
    [string]$ReportFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Resolve-CodexExecutable {
    param([string]$ExplicitPath)

    if ($ExplicitPath) {
        if (Test-Path -LiteralPath $ExplicitPath -PathType Leaf) {
            return (Resolve-Path -LiteralPath $ExplicitPath).Path
        }
        $cmd = Get-Command -Name $ExplicitPath -ErrorAction SilentlyContinue
        if ($cmd) { return $cmd.Source }
        throw "Specified Codex executable not found: $ExplicitPath"
    }

    $inPath = Get-Command -Name 'codex' -ErrorAction SilentlyContinue
    if ($inPath) {
        return $inPath.Source
    }

    # Check common per-user and machine-wide install locations in case running under a different admin account.
    $candidates = @(
        (Join-Path -Path $env:USERPROFILE -ChildPath 'scoop\shims\codex.exe')
        (Join-Path -Path $env:ProgramData -ChildPath 'scoop\shims\codex.exe')
        (Join-Path -Path $env:APPDATA -ChildPath 'npm\codex.cmd')
    )
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            return $candidate
        }
    }

    $userShims = @(Get-ChildItem -Path 'C:\Users\*\scoop\shims\codex.exe' -ErrorAction SilentlyContinue | Select-Object -First 1)
    if ($userShims.Count -gt 0) {
        return $userShims[0].FullName
    }

    throw 'Codex CLI was not found on PATH or in standard installation locations. Pass -CodexPath explicitly.'
}

function New-CombinedPrompt {
    param(
        [string]$BasePrompt,
        [string]$WorkspaceRoot,
        [string]$SnapshotsDir,
        [System.IO.FileInfo[]]$Files
    )

    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.AppendLine($BasePrompt.TrimEnd())
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('---')
    [void]$sb.AppendLine('## Dostupné exporty ve složce output')
    [void]$sb.AppendLine("Pracovní adresář projektu: $WorkspaceRoot")
    [void]$sb.AppendLine("Složka s exporty: $SnapshotsDir")
    [void]$sb.AppendLine('Poznámka: `/output/*` je v `.gitignore`, proto soubory otevírej nebo prohledávej přímo podle jejich cesty (např. přes PowerShell, Python nebo `rg --no-ignore`). Velké `.jsonl` soubory registru zpracovávej proudově a filtrováním, nenačítej celý soubor najednou do paměti.')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('Seznam souborů ke kontrole:')

    foreach ($file in $Files) {
        $sizeLabel = if ($file.Length -ge 1MB) {
            '{0:N2} MB' -f ($file.Length / 1MB)
        }
        else {
            '{0:N1} KB' -f ($file.Length / 1KB)
        }
        [void]$sb.AppendLine(('- `{0}` ({1}) -> `{2}`' -f $file.Name, $sizeLabel, $file.FullName))
    }

    return $sb.ToString()
}

$baseDir = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }

if (-not $OutputDir) {
    $OutputDir = Join-Path -Path $baseDir -ChildPath 'output'
}
if (-not $PromptFile) {
    $PromptFile = Join-Path -Path $baseDir -ChildPath 'prompt.txt'
}

if (-not (Test-Path -LiteralPath $PromptFile -PathType Leaf)) {
    throw "Prompt file not found: $PromptFile"
}
if (-not (Test-Path -LiteralPath $OutputDir -PathType Container)) {
    throw "Output directory not found: $OutputDir"
}

$snapshotFiles = @(Get-ChildItem -LiteralPath $OutputDir -File | Sort-Object Name)
if ($snapshotFiles.Count -eq 0) {
    throw "No snapshot files found in '$OutputDir'. Run the collector scripts first."
}

$codexExe = Resolve-CodexExecutable -ExplicitPath $CodexPath
$promptText = [System.IO.File]::ReadAllText($PromptFile, [System.Text.UTF8Encoding]::new($false))
if (-not $promptText.Trim()) {
    throw "Prompt file is empty: $PromptFile"
}

$fullPrompt = New-CombinedPrompt -BasePrompt $promptText -WorkspaceRoot $baseDir -SnapshotsDir $OutputDir -Files $snapshotFiles

$codexArgs = [System.Collections.Generic.List[string]]::new()
$codexArgs.Add('exec')
$codexArgs.Add('--cd')
$codexArgs.Add($baseDir)
$codexArgs.Add('--sandbox')
$codexArgs.Add('danger-full-access')
$codexArgs.Add('--skip-git-repo-check')

if ($Model) {
    $codexArgs.Add('--model')
    $codexArgs.Add($Model)
}
if ($ReportFile) {
    $codexArgs.Add('--output-last-message')
    $codexArgs.Add($ReportFile)
}
$codexArgs.Add('-')

if ($PSCmdlet.ShouldProcess($codexExe, "Analyze $($snapshotFiles.Count) file(s) from '$OutputDir'")) {
    $prevEncoding = $OutputEncoding
    $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    try {
        $fullPrompt | & $codexExe @codexArgs
        if ($LASTEXITCODE -ne 0) {
            throw "Codex CLI exited with non-zero exit code: $LASTEXITCODE"
        }
    }
    finally {
        $OutputEncoding = $prevEncoding
    }
}
