<#
.SYNOPSIS
    Exports all events from the Windows System event log for the last seven days.

.DESCRIPTION
    Streams the event records, including each event's complete XML and rendered
    message when available, to a UTF-8 JSON snapshot in the output directory.

.NOTES
    Assumes execution with Administrator privileges.
#>
[CmdletBinding()]
param(
    [Parameter()]
    [string]$OutputDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $OutputDir) {
    $baseDir = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
    $OutputDir = Join-Path -Path $baseDir -ChildPath 'output'
}

if (-not (Test-Path -LiteralPath $OutputDir -PathType Container)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

$exportedAt = Get-Date
$periodStart = $exportedAt.AddDays(-7)
$filter = @{
    LogName   = 'System'
    StartTime = $periodStart
    EndTime   = $exportedAt
}

$outputFile = Join-Path -Path $OutputDir -ChildPath ("systemlog_{0}.json" -f $exportedAt.ToString('yyyyMMdd_HHmmss'))
$temporaryFile = Join-Path -Path $OutputDir -ChildPath ("systemlog_{0}.tmp" -f [guid]::NewGuid().ToString('N'))
$writer = $null
$eventCount = 0

try {
    $writer = [System.IO.StreamWriter]::new($temporaryFile, $false, [System.Text.UTF8Encoding]::new($false))

    $header = [PSCustomObject]@{
        ExportedAt   = $exportedAt.ToString('o')
        ComputerName = $env:COMPUTERNAME
        LogName      = 'System'
        PeriodStart  = $periodStart.ToString('o')
        PeriodEnd    = $exportedAt.ToString('o')
    } | ConvertTo-Json -Compress -Depth 3

    [void]$writer.Write($header.Substring(0, $header.Length - 1))
    [void]$writer.Write(',"Events":[')

    try {
        Get-WinEvent -FilterHashtable $filter -ErrorAction Stop | ForEach-Object {
            $eventRecord = $_
            $message = $null
            try {
                $message = $eventRecord.Message
            }
            catch {
                $message = $null
            }

            $eventProperties = $eventRecord.Properties
            $eventData = [System.Array]::CreateInstance([object], $eventProperties.Count)
            for ($eventPropertyIndex = 0; $eventPropertyIndex -lt $eventProperties.Count; $eventPropertyIndex++) {
                $eventData.SetValue($eventProperties[$eventPropertyIndex].Value, $eventPropertyIndex)
            }

            $event = [PSCustomObject]@{
                TimeCreated       = if ($eventRecord.TimeCreated) { $eventRecord.TimeCreated.ToString('o') } else { $null }
                ProviderName      = $eventRecord.ProviderName
                Id                = $eventRecord.Id
                Version           = $eventRecord.Version
                Level             = $eventRecord.Level
                LevelDisplayName  = $eventRecord.LevelDisplayName
                Task              = $eventRecord.Task
                Opcode            = $eventRecord.Opcode
                Keywords          = $eventRecord.Keywords
                RecordId          = $eventRecord.RecordId
                MachineName       = $eventRecord.MachineName
                UserId            = if ($eventRecord.UserId) { $eventRecord.UserId.ToString() } else { $null }
                ProcessId         = $eventRecord.ProcessId
                ThreadId          = $eventRecord.ThreadId
                ActivityId        = if ($eventRecord.ActivityId) { $eventRecord.ActivityId.ToString() } else { $null }
                RelatedActivityId = if ($eventRecord.RelatedActivityId) { $eventRecord.RelatedActivityId.ToString() } else { $null }
                EventData         = $eventData
                Message           = $message
                Xml               = $eventRecord.ToXml()
            }

            if ($eventCount -gt 0) {
                [void]$writer.Write(',')
            }

            $eventJson = $event | ConvertTo-Json -Compress -Depth 6
            [void]$writer.Write($eventJson)
            $eventCount++
        }
    }
    catch {
        if ($_.FullyQualifiedErrorId -notlike 'NoMatchingEventsFound,*') {
            throw
        }
    }

    [void]$writer.Write('],"TotalCount":')
    [void]$writer.Write($eventCount.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    [void]$writer.Write('}')
    $writer.Dispose()
    $writer = $null

    Move-Item -LiteralPath $temporaryFile -Destination $outputFile -Force
}
finally {
    if ($null -ne $writer) {
        $writer.Dispose()
    }
    if (Test-Path -LiteralPath $temporaryFile -PathType Leaf) {
        Remove-Item -LiteralPath $temporaryFile -Force
    }
}

Write-Output "Exported $eventCount System events from the last 7 days to $outputFile"
