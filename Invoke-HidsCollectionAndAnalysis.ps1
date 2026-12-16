<#
.SYNOPSIS
    Clears output/, creates all HIDS snapshots, then runs Codex analysis.

.DESCRIPTION
    Runs the four collectors in sequence and invokes Invoke-CodexAnalysis.ps1
    after all snapshots have been created. All paths are resolved from this
    script's location so the script can be run by Task Scheduler from any
    working directory.

.NOTES
    Intended for an elevated Administrator account. Use -WhatIf to preview the
    workflow without deleting files, collecting data, or starting Codex.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = if ($PSScriptRoot) {
    [System.IO.Path]::GetFullPath($PSScriptRoot)
}
else {
    [System.IO.Path]::GetFullPath((Get-Location).Path)
}

$outputDir = [System.IO.Path]::GetFullPath((Join-Path -Path $repoRoot -ChildPath 'output'))
$promptFile = Join-Path -Path $repoRoot -ChildPath 'prompt.txt'
$collectorNames = @(
    'Export-Services.ps1'
    'Export-ScheduledTasks.ps1'
    'Export-Registry.ps1'
    'Export-Processes.ps1'
)
$expectedExports = @(
    'services_*.json'
    'tasks_*.json'
    'registry_*.jsonl'
    'processes_*.json'
)

function Clear-OutputDirectoryContents {
    param([string]$DirectoryPath)

    foreach ($item in @(Get-ChildItem -LiteralPath $DirectoryPath -Force)) {
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            Remove-Item -LiteralPath $item.FullName -Force
        }
        elseif ($item.PSIsContainer) {
            Clear-OutputDirectoryContents -DirectoryPath $item.FullName
            Remove-Item -LiteralPath $item.FullName -Force
        }
        else {
            Remove-Item -LiteralPath $item.FullName -Force
        }
    }
}

try {
    if (-not (Test-Path -LiteralPath $promptFile -PathType Leaf)) {
        throw "Prompt file not found: $promptFile"
    }

    foreach ($collectorName in $collectorNames) {
        $collectorPath = Join-Path -Path $repoRoot -ChildPath $collectorName
        if (-not (Test-Path -LiteralPath $collectorPath -PathType Leaf)) {
            throw "Collector script not found: $collectorPath"
        }
    }

    if ($PSCmdlet.ShouldProcess($outputDir, 'Clear output, create all exports, and run Codex analysis')) {
        if (Test-Path -LiteralPath $outputDir) {
            $outputItem = Get-Item -LiteralPath $outputDir -Force
            if (-not $outputItem.PSIsContainer) {
                throw "Output path exists but is not a directory: $outputDir"
            }
            if (($outputItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to clear output because it is a reparse point: $outputDir"
            }

            Clear-OutputDirectoryContents -DirectoryPath $outputDir
        }
        else {
            New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
        }

        foreach ($collectorName in $collectorNames) {
            $collectorPath = Join-Path -Path $repoRoot -ChildPath $collectorName
            Write-Output "=== Running $collectorName ==="
            & $collectorPath -OutputDir $outputDir
        }

        foreach ($pattern in $expectedExports) {
            $matchingFiles = @(Get-ChildItem -LiteralPath $outputDir -File -Filter $pattern)
            if ($matchingFiles.Count -ne 1 -or $matchingFiles[0].Length -le 0) {
                throw "Expected exactly one non-empty export matching '$pattern' in '$outputDir'; found $($matchingFiles.Count)."
            }
        }

        $analysisScript = Join-Path -Path $repoRoot -ChildPath 'Invoke-CodexAnalysis.ps1'
        Write-Output '=== Running Invoke-CodexAnalysis.ps1 ==='
        & $analysisScript -OutputDir $outputDir -PromptFile $promptFile
    }
}
catch {
    [Console]::Error.WriteLine("ai-hids collection/analysis failed: $($_.Exception.Message)")
    exit 1
}
