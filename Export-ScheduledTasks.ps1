<#
.SYNOPSIS
    Exports a complete inventory of Windows Task Scheduler tasks to JSON.

.DESCRIPTION
    Collects task definitions, principals, settings, triggers (including WNF trigger
    details from task XML), actions, runtime history, running engine instances, and
    TaskCache registry metadata (including any registry-only tasks), then writes the
    snapshot to the output directory.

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

$script:SessionStateChangeMap = @{
    1 = 'ConsoleConnect'
    2 = 'ConsoleDisconnect'
    3 = 'RemoteConnect'
    4 = 'RemoteDisconnect'
    7 = 'SessionLock'
    8 = 'SessionUnlock'
}

function Get-OptionalProperty {
    param(
        [object]$InputObject,
        [string]$PropertyName
    )

    if ($null -eq $InputObject) { return $null }
    $prop = $InputObject.PSObject.Properties[$PropertyName]
    if ($null -ne $prop) { return $prop.Value }
    return $null
}

function ConvertFrom-SddlBytes {
    param([object]$RawBytes)

    if ($null -eq $RawBytes) { return $null }
    try {
        [byte[]]$bytes = $RawBytes
        if ($bytes.Length -lt 20) { return $null }
        return ([System.Security.AccessControl.RawSecurityDescriptor]::new($bytes, 0)).GetSddlForm('All')
    }
    catch {
        return $null
    }
}

function ConvertFrom-CimInstance {
    param([Microsoft.Management.Infrastructure.CimInstance]$CimObject)

    if ($null -eq $CimObject) { return $null }

    $result = [ordered]@{
        CimType = $CimObject.CimClass.CimClassName
    }

    foreach ($prop in $CimObject.CimInstanceProperties) {
        $rawVal = $prop.Value
        $psVal = Get-OptionalProperty -InputObject $CimObject -PropertyName $prop.Name

        # Use ETS-adapted enum names (e.g. Limited, ServiceAccount) when available, falling back to raw CIM values.
        if ($psVal -is [enum]) {
            $result[$prop.Name] = $psVal.ToString()
        }
        elseif ($rawVal -is [Microsoft.Management.Infrastructure.CimInstance]) {
            $result[$prop.Name] = ConvertFrom-CimInstance -CimObject $rawVal
        }
        elseif ($prop.CimType -like '*Array') {
            $items = @(
                if ($null -ne $rawVal) {
                    foreach ($item in $rawVal) {
                        if ($item -is [Microsoft.Management.Infrastructure.CimInstance]) {
                            ConvertFrom-CimInstance -CimObject $item
                        }
                        elseif ($item -is [enum]) {
                            $item.ToString()
                        }
                        else {
                            $item
                        }
                    }
                }
            )
            $result[$prop.Name] = $items
        }
        elseif ($rawVal -is [datetime]) {
            $result[$prop.Name] = $rawVal.ToString('o')
        }
        else {
            $result[$prop.Name] = $rawVal
        }
    }

    return [PSCustomObject]$result
}

function Get-ComTaskData {
    $xmlByPath = [hashtable]::new([StringComparer]::OrdinalIgnoreCase)
    $runningByPath = [hashtable]::new([StringComparer]::OrdinalIgnoreCase)

    $service = New-Object -ComObject Schedule.Service
    $service.Connect()

    function Read-ComFolder {
        param([object]$Folder)

        foreach ($task in $Folder.GetTasks(1)) {
            $xmlByPath[$task.Path] = $task.Xml
        }
        foreach ($subFolder in $Folder.GetFolders(0)) {
            Read-ComFolder -Folder $subFolder
        }
    }

    Read-ComFolder -Folder ($service.GetFolder('\'))

    foreach ($running in $service.GetRunningTasks(1)) {
        if (-not $runningByPath.ContainsKey($running.Path)) {
            $runningByPath[$running.Path] = [System.Collections.Generic.List[object]]::new()
        }
        $runningByPath[$running.Path].Add([PSCustomObject]@{
            EnginePID     = $running.EnginePID
            CurrentAction = $running.CurrentAction
            InstanceGuid  = $running.InstanceGuid
        })
    }

    return @{
        XmlByPath     = $xmlByPath
        RunningByPath = $runningByPath
    }
}

function Get-XmlTriggerNodes {
    param([string]$XmlText)

    if (-not $XmlText) { return @() }

    try {
        [xml]$doc = $XmlText
        $triggersNode = Get-OptionalProperty -InputObject $doc.Task -PropertyName 'Triggers'
        if ($null -eq $triggersNode) { return @() }
        return @($triggersNode.ChildNodes | Where-Object { $_ -is [System.Xml.XmlElement] })
    }
    catch {
        return @()
    }
}

function Get-TaskRegistryCache {
    $treeRoot = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree'
    $tasksRoot = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tasks'
    $byPath = [hashtable]::new([StringComparer]::OrdinalIgnoreCase)

    try {
        if (-not (Test-Path -LiteralPath $treeRoot)) {
            return $byPath
        }

        $rootPrefix = (Get-Item -LiteralPath $treeRoot).Name
        foreach ($key in (Get-ChildItem -LiteralPath $treeRoot -Recurse -ErrorAction SilentlyContinue)) {
            $treeProps = Get-ItemProperty -LiteralPath $key.PSPath -ErrorAction SilentlyContinue
            $taskId = Get-OptionalProperty $treeProps 'Id'
            if (-not $taskId) { continue }

            $relPath = $key.Name.Substring($rootPrefix.Length)
            if (-not $relPath.StartsWith('\')) { $relPath = '\' + $relPath }

            $sdBytes = Get-OptionalProperty $treeProps 'SD'
            $taskEntryPath = Join-Path -Path $tasksRoot -ChildPath $taskId
            $taskProps = Get-ItemProperty -LiteralPath $taskEntryPath -ErrorAction SilentlyContinue

            $byPath[$relPath] = [PSCustomObject]@{
                Uri                = $relPath
                Id                 = $taskId
                Index              = Get-OptionalProperty $treeProps 'Index'
                HasSd              = ($null -ne $sdBytes)
                SecuritySddl       = ConvertFrom-SddlBytes -RawBytes $sdBytes
                Author             = Get-OptionalProperty $taskProps 'Author'
                SecurityDescriptor = Get-OptionalProperty $taskProps 'SecurityDescriptor'
            }
        }
    }
    catch [System.Security.SecurityException] {
        # TaskCache keys are restricted to Administrators/SYSTEM; skip gracefully if non-elevated.
    }

    return $byPath
}

function Convert-TaskActions {
    param([object]$Actions)

    return @(
        if ($null -ne $Actions) {
            foreach ($action in $Actions) {
                ConvertFrom-CimInstance -CimObject $action
            }
        }
    )
}

function Convert-TaskTriggers {
    param(
        [object]$Triggers,
        [string]$XmlText
    )

    $triggerList = @($Triggers | Where-Object { $null -ne $_ })
    if ($triggerList.Count -eq 0) { return @() }

    $xmlNodes = @(Get-XmlTriggerNodes -XmlText $XmlText)

    return @(
        for ($i = 0; $i -lt $triggerList.Count; $i++) {
            $converted = ConvertFrom-CimInstance -CimObject $triggerList[$i]

            if ($converted.CimType -eq 'MSFT_TaskSessionStateChangeTrigger') {
                $code = Get-OptionalProperty $converted 'StateChange'
                if ($null -ne $code -and $script:SessionStateChangeMap.ContainsKey([int]$code)) {
                    $converted | Add-Member -NotePropertyName 'StateChangeName' -NotePropertyValue $script:SessionStateChangeMap[[int]$code]
                }
            }

            if ($i -lt $xmlNodes.Count) {
                $node = $xmlNodes[$i]
                $converted | Add-Member -NotePropertyName 'TriggerKind' -NotePropertyValue $node.LocalName

                # WnfStateChangeTrigger properties (StateName, Data) are only exposed in task XML.
                if ($node.LocalName -eq 'WnfStateChangeTrigger') {
                    $converted | Add-Member -NotePropertyName 'StateName' -NotePropertyValue (Get-OptionalProperty $node 'StateName')
                    $converted | Add-Member -NotePropertyName 'Data' -NotePropertyValue (Get-OptionalProperty $node 'Data')
                }
            }

            $converted
        }
    )
}

function Format-TaskDateTime {
    param(
        [object]$Value,
        [switch]$FilterNeverRunSentinel
    )

    if ($null -eq $Value -or $Value -eq '') { return $null }
    if ($Value -is [datetime]) {
        if ($FilterNeverRunSentinel -and $Value.Year -le 1999) { return $null }
        return $Value.ToString('o')
    }
    return [string]$Value
}

function New-ScheduledTaskRecord {
    param(
        [string]$Uri,
        [object]$Task,
        [object]$TaskInfo,
        [hashtable]$ComData,
        [hashtable]$RegCache
    )

    $reg = $RegCache[$Uri]
    $xmlText = $ComData.XmlByPath[$Uri]
    $running = @(if ($ComData.RunningByPath.ContainsKey($Uri)) { $ComData.RunningByPath[$Uri] })

    $lastResult = Get-OptionalProperty $TaskInfo 'LastTaskResult'
    $lastResultHex = if ($null -ne $lastResult) { '0x{0:X8}' -f [uint32]$lastResult } else { $null }

    $enabled = if ($Task -and $Task.Settings) {
        [bool]$Task.Settings.Enabled
    }
    else {
        $null
    }

    $taskPath = if ($Task) {
        $Task.TaskPath
    }
    else {
        $lastSlash = $Uri.LastIndexOf('\')
        if ($lastSlash -ge 0) { $Uri.Substring(0, $lastSlash + 1) } else { '\' }
    }

    $taskName = if ($Task) {
        $Task.TaskName
    }
    else {
        $lastSlash = $Uri.LastIndexOf('\')
        if ($lastSlash -ge 0) { $Uri.Substring($lastSlash + 1) } else { $Uri }
    }

    $securityDescriptor = if ($Task -and $Task.SecurityDescriptor) {
        $Task.SecurityDescriptor
    }
    elseif ($reg -and $reg.SecurityDescriptor) {
        $reg.SecurityDescriptor
    }
    elseif ($reg -and $reg.SecuritySddl) {
        $reg.SecuritySddl
    }
    else {
        $null
    }

    return [PSCustomObject]@{
        URI                = $Uri
        TaskPath           = $taskPath
        TaskName           = $taskName
        State              = if ($Task) { $Task.State.ToString() } else { $null }
        Enabled            = $enabled
        Author             = if ($Task -and $Task.Author) { $Task.Author } elseif ($reg) { $reg.Author } else { $null }
        Description        = if ($Task) { $Task.Description } else { $null }
        Documentation      = if ($Task) { $Task.Documentation } else { $null }
        Source             = if ($Task) { $Task.Source } else { $null }
        Version            = if ($Task) { $Task.Version } else { $null }
        Date               = Format-TaskDateTime (Get-OptionalProperty $Task 'Date')
        SecurityDescriptor = $securityDescriptor
        Principal          = if ($Task) { ConvertFrom-CimInstance -CimObject $Task.Principal } else { $null }
        Settings           = if ($Task) { ConvertFrom-CimInstance -CimObject $Task.Settings } else { $null }
        Triggers           = @(if ($Task) { Convert-TaskTriggers -Triggers $Task.Triggers -XmlText $xmlText })
        Actions            = @(if ($Task) { Convert-TaskActions -Actions $Task.Actions })
        LastRunTime        = Format-TaskDateTime (Get-OptionalProperty $TaskInfo 'LastRunTime') -FilterNeverRunSentinel
        LastTaskResult     = $lastResult
        LastTaskResultHex  = $lastResultHex
        NextRunTime        = Format-TaskDateTime (Get-OptionalProperty $TaskInfo 'NextRunTime') -FilterNeverRunSentinel
        NumberOfMissedRuns = Get-OptionalProperty $TaskInfo 'NumberOfMissedRuns'
        RunningInstances   = $running
        RegistryTaskId     = if ($reg) { $reg.Id } else { $null }
        RegistryIndex      = if ($reg) { $reg.Index } else { $null }
        RegistryHasSd      = if ($reg) { $reg.HasSd } else { $null }
        InTaskScheduler    = ($null -ne $Task)
        InRegistry         = ($null -ne $reg)
    }
}

if (-not $OutputDir) {
    $baseDir = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
    $OutputDir = Join-Path -Path $baseDir -ChildPath 'output'
}

if (-not (Test-Path -LiteralPath $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

$tasksByUri = [hashtable]::new([StringComparer]::OrdinalIgnoreCase)
$infoByUri = [hashtable]::new([StringComparer]::OrdinalIgnoreCase)

foreach ($task in (Get-ScheduledTask)) {
    $tasksByUri[$task.URI] = $task
    $infoByUri[$task.URI] = $task | Get-ScheduledTaskInfo -ErrorAction SilentlyContinue
}

$comData = Get-ComTaskData
$regCache = Get-TaskRegistryCache

$allUris = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($uri in $tasksByUri.Keys) { [void]$allUris.Add($uri) }
foreach ($uri in $regCache.Keys) { [void]$allUris.Add($uri) }

$records = @(
    $allUris | Sort-Object | ForEach-Object {
        New-ScheduledTaskRecord -Uri $_ -Task $tasksByUri[$_] -TaskInfo $infoByUri[$_] -ComData $comData -RegCache $regCache
    }
)

$timestamp = Get-Date
$payload = [PSCustomObject]@{
    ExportedAt   = $timestamp.ToString('o')
    ComputerName = $env:COMPUTERNAME
    TotalCount   = $records.Count
    Tasks        = $records
}

$outputFile = Join-Path -Path $OutputDir -ChildPath ("tasks_{0}.json" -f $timestamp.ToString('yyyyMMdd_HHmmss'))
$json = $payload | ConvertTo-Json -Depth 10
[System.IO.File]::WriteAllText($outputFile, $json, [System.Text.UTF8Encoding]::new($false))

Write-Output "Exported $($records.Count) scheduled tasks to $outputFile"
