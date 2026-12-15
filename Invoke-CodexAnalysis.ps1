<#
.SYNOPSIS
    Runs installed Codex CLI analysis against existing snapshot files in output/.

.DESCRIPTION
    Collects all existing snapshot files from the output directory, combines their
    manifest with the instructions in prompt.txt, validates optional model and
    reasoning-effort settings against the local Codex model catalog, and invokes
    `codex exec` non-interactively in danger-full-access mode (approval_policy=never).
    If applying or validating the model/reasoning settings fails, immediately
    displays a system-wide alert via Show-AlertPopup.ps1 (with msg.exe fallback).

.PARAMETER Model
    Optional Codex model slug (e.g. gpt-6-luna, gpt-5.6-terra, gpt-5.6-luna).

.PARAMETER ReasoningEffort
    Optional reasoning effort level (e.g. low, medium, high, xhigh, max, ultra).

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
    [Alias('Effort')]
    [string]$ReasoningEffort,

    [Parameter()]
    [string]$ReportFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:KnownReasoningEfforts = @('none', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max', 'ultra')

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

function Send-FailureAlert {
    param(
        [string]$BaseDir,
        [string]$Title,
        [string]$Message
    )

    $popupScript = Join-Path -Path $BaseDir -ChildPath 'Show-AlertPopup.ps1'
    if (Test-Path -LiteralPath $popupScript -PathType Leaf) {
        try {
            & $popupScript -Title $Title -Message $Message -Severity Error -WhatIf:$WhatIfPreference | Out-Null
            return
        }
        catch {
            Write-Warning "Show-AlertPopup.ps1 failed: $($_.Exception.Message)"
        }
    }

    $msgExe = Get-Command -Name 'msg.exe' -ErrorAction SilentlyContinue
    if ($msgExe -and -not $WhatIfPreference) {
        try {
            & $msgExe.Source '*' '/TIME:0' "$Title`r`n`r`n$Message" | Out-Null
        }
        catch {
            Write-Warning "msg.exe fallback failed: $($_.Exception.Message)"
        }
    }
}

function Get-ConfiguredDefaultModel {
    $codexHome = if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path -Path $env:USERPROFILE -ChildPath '.codex' }
    $configPath = Join-Path -Path $codexHome -ChildPath 'config.toml'
    if (-not (Test-Path -LiteralPath $configPath -PathType Leaf)) {
        return $null
    }

    foreach ($line in (Get-Content -LiteralPath $configPath -Encoding UTF8 -ErrorAction SilentlyContinue)) {
        if ($line -match '^\s*\[') { break }
        if ($line -match '^\s*model\s*=\s*["'']([^"'']+)["'']') {
            return $Matches[1]
        }
    }
    return $null
}

function Get-CodexModelCatalog {
    param([string]$CodexExe)

    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $raw = (& $CodexExe 'debug' 'models' 2>$null) -join "`n"
        if ($LASTEXITCODE -ne 0 -or -not $raw.Trim()) {
            return $null
        }
        $parsed = $raw | ConvertFrom-Json -ErrorAction Stop
        if ($parsed -and $parsed.PSObject.Properties['models']) {
            return @($parsed.models)
        }
    }
    catch {
        return $null
    }
    finally {
        $ErrorActionPreference = $prevEap
    }
    return $null
}

function Resolve-ValidatedModelSettings {
    param(
        [string]$CodexExe,
        [bool]$HasModelParam,
        [string]$RequestedModel,
        [bool]$HasEffortParam,
        [string]$RequestedEffort
    )

    $resolvedModel = $null
    $resolvedEffort = $null

    if ($HasModelParam) {
        if ([string]::IsNullOrWhiteSpace($RequestedModel)) {
            throw 'Byl zadán prázdný parametr -Model.'
        }
        $resolvedModel = $RequestedModel.Trim()
    }

    if ($HasEffortParam) {
        if ([string]::IsNullOrWhiteSpace($RequestedEffort)) {
            throw 'Byl zadán prázdný parametr -ReasoningEffort.'
        }
        $resolvedEffort = $RequestedEffort.Trim().ToLowerInvariant()
    }

    if (-not $HasModelParam -and -not $HasEffortParam) {
        return [PSCustomObject]@{
            Model           = $null
            ReasoningEffort = $null
        }
    }

    $catalog = @(Get-CodexModelCatalog -CodexExe $CodexExe | Where-Object { $null -ne $_ })
    if ($catalog.Count -gt 0) {
        $targetModelEntry = $null
        $effectiveModelName = if ($resolvedModel) { $resolvedModel } else { Get-ConfiguredDefaultModel }

        if ($effectiveModelName) {
            $targetModelEntry = $catalog | Where-Object { $_.slug -ieq $effectiveModelName } | Select-Object -First 1
        }

        if ($resolvedModel) {
            if ($null -eq $targetModelEntry) {
                $available = ($catalog | ForEach-Object { $_.slug }) -join ', '
                throw "Nepodporovaný nebo neznámý model '$resolvedModel'. Dostupné modely: $available"
            }
            $resolvedModel = $targetModelEntry.slug
        }

        if ($resolvedEffort) {
            if ($targetModelEntry -and $targetModelEntry.PSObject.Properties['supported_reasoning_levels']) {
                $supported = @($targetModelEntry.supported_reasoning_levels | ForEach-Object { $_.effort.ToLowerInvariant() })
                if ($resolvedEffort -notin $supported) {
                    throw "Úroveň uvažování '$resolvedEffort' není podporována pro model '$($targetModelEntry.slug)'. Podporované hodnoty: $($supported -join ', ')"
                }
            }
            elseif ($resolvedEffort -notin $script:KnownReasoningEfforts) {
                throw "Neplatná úroveň uvažování '$resolvedEffort'. Podporované hodnoty: $($script:KnownReasoningEfforts -join ', ')"
            }
        }
    }
    elseif ($resolvedEffort -and ($resolvedEffort -notin $script:KnownReasoningEfforts)) {
        throw "Neplatná úroveň uvažování '$resolvedEffort'. Podporované hodnoty: $($script:KnownReasoningEfforts -join ', ')"
    }

    return [PSCustomObject]@{
        Model           = $resolvedModel
        ReasoningEffort = $resolvedEffort
    }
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
$hasModelParam = $PSBoundParameters.ContainsKey('Model')
$hasEffortParam = $PSBoundParameters.ContainsKey('ReasoningEffort')

try {
    $settings = Resolve-ValidatedModelSettings `
        -CodexExe $codexExe `
        -HasModelParam $hasModelParam `
        -RequestedModel $Model `
        -HasEffortParam $hasEffortParam `
        -RequestedEffort $ReasoningEffort
}
catch {
    $errMsg = $_.Exception.Message
    Send-FailureAlert -BaseDir $baseDir -Title 'ai-hids: Chyba nastavení Codex' -Message "Nepodařilo se nastavit model nebo úroveň uvažování Codex:`r`n$errMsg"
    throw
}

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
$codexArgs.Add('-c')
$codexArgs.Add('approval_policy=never')
$codexArgs.Add('--skip-git-repo-check')

if ($settings.Model) {
    $codexArgs.Add('--model')
    $codexArgs.Add($settings.Model)
}
if ($settings.ReasoningEffort) {
    $codexArgs.Add('-c')
    $codexArgs.Add("model_reasoning_effort=$($settings.ReasoningEffort)")
}
if ($ReportFile) {
    $codexArgs.Add('--output-last-message')
    $codexArgs.Add($ReportFile)
}
$codexArgs.Add('-')

if ($PSCmdlet.ShouldProcess($codexExe, "Analyze $($snapshotFiles.Count) file(s) from '$OutputDir'")) {
    $prevEncoding = $OutputEncoding
    $prevEap = $ErrorActionPreference
    $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $ErrorActionPreference = 'Continue'
    $capturedLines = [System.Collections.Generic.List[string]]::new()

    try {
        $fullPrompt | & $codexExe @codexArgs 2>&1 | ForEach-Object {
            $lineText = if ($_ -is [System.Management.Automation.ErrorRecord]) {
                $_.Exception.Message
            }
            else {
                [string]$_
            }
            $capturedLines.Add($lineText)
            Write-Output $lineText
        }

        if ($LASTEXITCODE -ne 0) {
            $errorSummary = @($capturedLines | Where-Object { $_ -match 'ERROR:|invalid_request_error|not supported|Invalid value' }) -join "`r`n"
            if (-not $errorSummary) {
                $errorSummary = ($capturedLines | Select-Object -Last 8) -join "`r`n"
            }

            $settingFailure = ($hasModelParam -or $hasEffortParam -or ($errorSummary -match 'model|reasoning|effort|config'))
            $alertTitle = if ($settingFailure) { 'ai-hids: Chyba nastavení Codex' } else { 'ai-hids: Chyba spuštění Codex' }
            $alertBody = "Codex CLI skončil s chybovým kódem ${LASTEXITCODE}."
            if ($settings.Model -or $settings.ReasoningEffort) {
                $alertBody += "`r`nModel: $($settings.Model) | ReasoningEffort: $($settings.ReasoningEffort)"
            }
            if ($errorSummary) {
                $alertBody += "`r`n$errorSummary"
            }

            Send-FailureAlert -BaseDir $baseDir -Title $alertTitle -Message $alertBody
            throw "Codex CLI exited with non-zero exit code ${LASTEXITCODE}: $errorSummary"
        }
    }
    finally {
        $OutputEncoding = $prevEncoding
        $ErrorActionPreference = $prevEap
    }
}
