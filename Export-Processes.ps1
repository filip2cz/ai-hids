<#
.SYNOPSIS
    Exports a complete inventory of currently running Windows processes to JSON.

.DESCRIPTION
    Collects process runtime state, parent-child relationships, owner/SID metadata,
    hosted Windows services, I/O and memory counters, and deduplicated executable
    metadata (SHA-256 hash, Authenticode signature, and FileVersionInfo), then writes
    the snapshot to the output directory.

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

function Convert-HundredNsToSeconds {
    param([object]$Value)

    if ($null -eq $Value) { return $null }
    return [math]::Round(([TimeSpan]::FromTicks([long]$Value)).TotalSeconds, 6)
}

function Get-FileSha256 {
    param([string]$FilePath)

    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::Open($FilePath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        try {
            $hashBytes = $sha256.ComputeHash($stream)
            return ([System.BitConverter]::ToString($hashBytes) -replace '-', '').ToLowerInvariant()
        }
        finally {
            $stream.Dispose()
        }
    }
    catch {
        return $null
    }
    finally {
        $sha256.Dispose()
    }
}

function Get-BinaryMetadata {
    param(
        [string]$FilePath,
        [hashtable]$Cache
    )

    if (-not $FilePath) { return $null }
    if ($Cache.ContainsKey($FilePath)) {
        return $Cache[$FilePath]
    }

    $exists = $false
    try {
        $exists = Test-Path -LiteralPath $FilePath -PathType Leaf
    }
    catch {
        $exists = $false
    }

    if (-not $exists) {
        $missing = [PSCustomObject]@{
            FileExists       = $false
            SizeBytes        = $null
            Sha256           = $null
            SignatureStatus  = $null
            SignerSubject    = $null
            SignerThumbprint = $null
            CompanyName      = $null
            ProductName      = $null
            FileDescription  = $null
            FileVersion      = $null
            OriginalFilename = $null
        }
        $Cache[$FilePath] = $missing
        return $missing
    }

    $sizeBytes = try { (Get-Item -LiteralPath $FilePath -ErrorAction Stop).Length } catch { $null }
    $sha256 = Get-FileSha256 -FilePath $FilePath

    $sigStatus = $null
    $signerSubject = $null
    $signerThumbprint = $null
    try {
        $sig = Get-AuthenticodeSignature -LiteralPath $FilePath -ErrorAction Stop
        if ($sig) {
            $sigStatus = $sig.Status.ToString()
            if ($sig.SignerCertificate) {
                $signerSubject = $sig.SignerCertificate.Subject
                $signerThumbprint = $sig.SignerCertificate.Thumbprint
            }
        }
    }
    catch {
        # Leave signature fields null if file cannot be read for signature verification.
    }

    $fvi = try { [System.Diagnostics.FileVersionInfo]::GetVersionInfo($FilePath) } catch { $null }

    $info = [PSCustomObject]@{
        FileExists       = $true
        SizeBytes        = $sizeBytes
        Sha256           = $sha256
        SignatureStatus  = $sigStatus
        SignerSubject    = $signerSubject
        SignerThumbprint = $signerThumbprint
        CompanyName      = if ($fvi) { $fvi.CompanyName } else { $null }
        ProductName      = if ($fvi) { $fvi.ProductName } else { $null }
        FileDescription  = if ($fvi) { $fvi.FileDescription } else { $null }
        FileVersion      = if ($fvi) { $fvi.FileVersion } else { $null }
        OriginalFilename = if ($fvi) { $fvi.OriginalFilename } else { $null }
    }

    $Cache[$FilePath] = $info
    return $info
}

function Get-ProcessOwnerInfo {
    param(
        [Microsoft.Management.Infrastructure.CimInstance]$CimProc,
        [string]$FallbackUserName
    )

    $owner = $null
    $ownerSid = $null

    try {
        $ownerRes = Invoke-CimMethod -InputObject $CimProc -MethodName 'GetOwner' -ErrorAction Stop
        if ($ownerRes -and $ownerRes.ReturnValue -eq 0 -and $ownerRes.User) {
            $owner = if ($ownerRes.Domain) { "$($ownerRes.Domain)\$($ownerRes.User)" } else { $ownerRes.User }
        }
    }
    catch {
        # Protected/kernel processes or transient exited processes may reject GetOwner.
    }

    if (-not $owner -and $FallbackUserName) {
        $owner = $FallbackUserName
    }

    try {
        $sidRes = Invoke-CimMethod -InputObject $CimProc -MethodName 'GetOwnerSid' -ErrorAction Stop
        if ($sidRes -and $sidRes.ReturnValue -eq 0 -and $sidRes.Sid) {
            $ownerSid = $sidRes.Sid
        }
    }
    catch {
        # Leave OwnerSid null if inaccessible.
    }

    return @{
        Owner    = $owner
        OwnerSid = $ownerSid
    }
}

function Get-HostedServicesByPid {
    $map = @{}
    foreach ($svc in (Get-CimInstance -ClassName Win32_Service -Filter 'ProcessId > 0')) {
        $procId = [uint32]$svc.ProcessId
        if (-not $map.ContainsKey($procId)) {
            $map[$procId] = [System.Collections.Generic.List[string]]::new()
        }
        $map[$procId].Add($svc.Name)
    }
    return $map
}

function Get-NetProcessMap {
    $map = @{}
    $procs = $null
    try {
        # IncludeUserName requires elevation; fall back gracefully to standard Get-Process if non-elevated.
        $procs = Get-Process -IncludeUserName -ErrorAction Stop
    }
    catch {
        $procs = Get-Process
    }

    foreach ($p in $procs) {
        $map[[uint32]$p.Id] = $p
    }
    return $map
}

function New-ProcessRecord {
    param(
        [Microsoft.Management.Infrastructure.CimInstance]$CimProc,
        [hashtable]$CimByPid,
        [hashtable]$NetByPid,
        [hashtable]$ServicesByPid,
        [hashtable]$BinaryCache
    )

    $procId = [uint32]$CimProc.ProcessId
    $ppid = [uint32]$CimProc.ParentProcessId
    $netProc = $NetByPid[$procId]

    $parentProc = $CimByPid[$ppid]
    $parentName = if ($parentProc) { $parentProc.Name } else { $null }
    $parentActive = $false
    if ($parentProc -and $procId -ne 0) {
        if ($null -eq $parentProc.CreationDate -or $null -eq $CimProc.CreationDate -or $parentProc.CreationDate -le $CimProc.CreationDate) {
            $parentActive = $true
        }
    }

    $fallbackUser = Get-OptionalProperty -InputObject $netProc -PropertyName 'UserName'
    $ownerInfo = Get-ProcessOwnerInfo -CimProc $CimProc -FallbackUserName $fallbackUser

    $priorityClass = try {
        if ($netProc -and $netProc.PriorityClass) { $netProc.PriorityClass.ToString() } else { $null }
    }
    catch {
        $null
    }

    $responding = try {
        if ($netProc) { [bool]$netProc.Responding } else { $null }
    }
    catch {
        $null
    }

    $mainWindowTitle = try {
        if ($netProc -and $netProc.MainWindowTitle) { $netProc.MainWindowTitle } else { $null }
    }
    catch {
        $null
    }

    $exePath = $CimProc.ExecutablePath
    if (-not $exePath -and $netProc) {
        $exePath = try { $netProc.Path } catch { $null }
    }

    $creationDate = if ($CimProc.CreationDate) {
        ([datetime]$CimProc.CreationDate).ToString('o')
    }
    else {
        $null
    }

    $procName = if ($netProc) { $netProc.ProcessName } else { [System.IO.Path]::GetFileNameWithoutExtension($CimProc.Name) }

    return [PSCustomObject]@{
        ProcessId             = $procId
        ParentProcessId       = $ppid
        ParentProcessName     = $parentName
        ParentActive          = $parentActive
        Name                  = $CimProc.Name
        ProcessName           = $procName
        SessionId             = $CimProc.SessionId
        Owner                 = $ownerInfo.Owner
        OwnerSid              = $ownerInfo.OwnerSid
        ExecutablePath        = $exePath
        CommandLine           = $CimProc.CommandLine
        CreationDate          = $creationDate
        Priority              = $CimProc.Priority
        PriorityClass         = $priorityClass
        ThreadCount           = $CimProc.ThreadCount
        HandleCount           = $CimProc.HandleCount
        WorkingSetBytes       = $CimProc.WorkingSetSize
        PeakWorkingSetKB      = $CimProc.PeakWorkingSetSize
        PrivatePageBytes      = $CimProc.PrivatePageCount
        VirtualSizeBytes      = $CimProc.VirtualSize
        PageFileUsageKB       = $CimProc.PageFileUsage
        PageFaults            = $CimProc.PageFaults
        KernelModeSeconds     = Convert-HundredNsToSeconds $CimProc.KernelModeTime
        UserModeSeconds       = Convert-HundredNsToSeconds $CimProc.UserModeTime
        ReadOperationCount    = $CimProc.ReadOperationCount
        WriteOperationCount   = $CimProc.WriteOperationCount
        ReadTransferBytes     = $CimProc.ReadTransferCount
        WriteTransferBytes    = $CimProc.WriteTransferCount
        MainWindowTitle       = $mainWindowTitle
        Responding            = $responding
        HostedServices        = @(if ($ServicesByPid.ContainsKey($procId)) { $ServicesByPid[$procId] | Sort-Object -Unique })
        FileInfo              = Get-BinaryMetadata -FilePath $exePath -Cache $BinaryCache
    }
}

if (-not $OutputDir) {
    $baseDir = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
    $OutputDir = Join-Path -Path $baseDir -ChildPath 'output'
}

if (-not (Test-Path -LiteralPath $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

$cimProcs = @(Get-CimInstance -ClassName Win32_Process)
$cimByPid = @{}
foreach ($cp in $cimProcs) {
    $cimByPid[[uint32]$cp.ProcessId] = $cp
}

$netByPid = Get-NetProcessMap
$servicesByPid = Get-HostedServicesByPid
$binaryCache = [hashtable]::new([StringComparer]::OrdinalIgnoreCase)

$records = @(
    $cimProcs | Sort-Object ProcessId | ForEach-Object {
        New-ProcessRecord -CimProc $_ -CimByPid $cimByPid -NetByPid $netByPid -ServicesByPid $servicesByPid -BinaryCache $binaryCache
    }
)

$timestamp = Get-Date
$payload = [PSCustomObject]@{
    ExportedAt   = $timestamp.ToString('o')
    ComputerName = $env:COMPUTERNAME
    TotalCount   = $records.Count
    Processes    = $records
}

$outputFile = Join-Path -Path $OutputDir -ChildPath ("processes_{0}.json" -f $timestamp.ToString('yyyyMMdd_HHmmss'))
$json = $payload | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText($outputFile, $json, [System.Text.UTF8Encoding]::new($false))

Write-Output "Exported $($records.Count) processes to $outputFile"
