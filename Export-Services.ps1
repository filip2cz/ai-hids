<#
.SYNOPSIS
    Exports a complete inventory of Windows system services and drivers to JSON.

.DESCRIPTION
    Collects runtime state, configuration, dependencies, ServiceDll paths, and
    security descriptors (SDDL) from WMI/CIM (Win32_BaseService, Win32_DependentService)
    and the Windows Registry (HKLM:\SYSTEM\CurrentControlSet\Services), then writes
    the resulting snapshot to the output directory.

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

$script:RegStartMap = @{
    0 = 'Boot'
    1 = 'System'
    2 = 'Auto'
    3 = 'Manual'
    4 = 'Disabled'
}

$script:RegErrorControlMap = @{
    0 = 'Ignore'
    1 = 'Normal'
    2 = 'Severe'
    3 = 'Critical'
}

$script:RegTypeFlags = @(
    @{ Mask = 1;   Label = 'Kernel Driver' }
    @{ Mask = 2;   Label = 'File System Driver' }
    @{ Mask = 4;   Label = 'Adapter' }
    @{ Mask = 8;   Label = 'Recognizer Driver' }
    @{ Mask = 16;  Label = 'Own Process' }
    @{ Mask = 32;  Label = 'Share Process' }
    @{ Mask = 64;  Label = 'User Service' }
    @{ Mask = 128; Label = 'User Service Instance' }
    @{ Mask = 256; Label = 'Interactive Process' }
)

function Convert-RegServiceType {
    param([Nullable[int]]$TypeValue)

    if ($null -eq $TypeValue) { return $null }
    $matched = foreach ($entry in $script:RegTypeFlags) {
        if (($TypeValue -band $entry.Mask) -eq $entry.Mask) { $entry.Label }
    }
    if ($matched) { return ($matched -join ', ') }
    return "0x{0:X}" -f $TypeValue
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

function Get-ServiceSddl {
    param([string]$ServiceKeyPath)

    $secProps = Get-ItemProperty -LiteralPath (Join-Path -Path $ServiceKeyPath -ChildPath 'Security') -ErrorAction SilentlyContinue
    $rawBytes = Get-OptionalProperty -InputObject $secProps -PropertyName 'Security'
    if ($null -eq $rawBytes) {
        return $null
    }

    try {
        # Cast back to [byte[]] because PowerShell function return streams unwrap arrays to [object[]].
        [byte[]]$bytes = $rawBytes
        if ($bytes.Length -lt 20) { return $null }
        return ([System.Security.AccessControl.RawSecurityDescriptor]::new($bytes, 0)).GetSddlForm('All')
    }
    catch {
        return $null
    }
}

function Get-DependencyMaps {
    $dependsOn = [hashtable]::new([StringComparer]::OrdinalIgnoreCase)
    $dependents = [hashtable]::new([StringComparer]::OrdinalIgnoreCase)

    foreach ($link in (Get-CimInstance -ClassName Win32_DependentService)) {
        $parent = $link.Antecedent.Name
        $child = $link.Dependent.Name
        if (-not $parent -or -not $child) { continue }

        if (-not $dependsOn.ContainsKey($child)) {
            $dependsOn[$child] = [System.Collections.Generic.List[string]]::new()
        }
        $dependsOn[$child].Add($parent)

        if (-not $dependents.ContainsKey($parent)) {
            $dependents[$parent] = [System.Collections.Generic.List[string]]::new()
        }
        $dependents[$parent].Add($child)
    }

    return @{
        DependsOn  = $dependsOn
        Dependents = $dependents
    }
}

function Get-RegistryServiceMap {
    $servicesRoot = 'HKLM:\SYSTEM\CurrentControlSet\Services'
    $map = [hashtable]::new([StringComparer]::OrdinalIgnoreCase)

    foreach ($key in (Get-ChildItem -LiteralPath $servicesRoot)) {
        $props = Get-ItemProperty -LiteralPath $key.PSPath -ErrorAction SilentlyContinue
        $params = Get-ItemProperty -LiteralPath (Join-Path -Path $key.PSPath -ChildPath 'Parameters') -ErrorAction SilentlyContinue

        $map[$key.PSChildName] = [PSCustomObject]@{
            Name               = $key.PSChildName
            Type               = Get-OptionalProperty $props 'Type'
            Start              = Get-OptionalProperty $props 'Start'
            DelayedAutostart   = Get-OptionalProperty $props 'DelayedAutostart'
            ErrorControl       = Get-OptionalProperty $props 'ErrorControl'
            ImagePath          = Get-OptionalProperty $props 'ImagePath'
            ObjectName         = Get-OptionalProperty $props 'ObjectName'
            DisplayName        = Get-OptionalProperty $props 'DisplayName'
            Description        = Get-OptionalProperty $props 'Description'
            Group              = Get-OptionalProperty $props 'Group'
            DependOnService    = @(Get-OptionalProperty $props 'DependOnService' | Where-Object { $_ })
            DependOnGroup      = @(Get-OptionalProperty $props 'DependOnGroup' | Where-Object { $_ })
            RequiredPrivileges = @(Get-OptionalProperty $props 'RequiredPrivileges' | Where-Object { $_ })
            ServiceSidType     = Get-OptionalProperty $props 'ServiceSidType'
            LaunchProtected    = Get-OptionalProperty $props 'LaunchProtected'
            FailureCommand     = Get-OptionalProperty $props 'FailureCommand'
            ServiceDll         = Get-OptionalProperty $params 'ServiceDll'
            SecuritySddl       = Get-ServiceSddl -ServiceKeyPath $key.PSPath
        }
    }

    return $map
}

function Resolve-ServiceDll {
    param(
        [string]$Name,
        [hashtable]$RegMap
    )

    $entry = $RegMap[$Name]
    if ($entry -and $entry.ServiceDll) {
        return $entry.ServiceDll
    }

    # Per-user service instances (<BaseName>_<LUID>) inherit Parameters\ServiceDll from their base template.
    if ($Name -match '^(.+)_[0-9a-fA-F]+$') {
        $template = $RegMap[$Matches[1]]
        if ($template -and $template.ServiceDll) {
            return $template.ServiceDll
        }
    }

    return $null
}

function Get-ServiceCategory {
    param(
        [object]$WmiEntry,
        [object]$RegEntry
    )

    if ($WmiEntry) {
        if ($WmiEntry.CreationClassName -eq 'Win32_SystemDriver') { return 'Driver' }
        return 'Service'
    }
    if ($RegEntry -and ($null -ne $RegEntry.Type)) {
        if (($RegEntry.Type -band 3) -ne 0 -or ($RegEntry.Type -band 8) -ne 0) { return 'Driver' }
        if (($RegEntry.Type -band 64) -ne 0) { return 'UserServiceTemplate' }
    }
    return 'RegistryEntry'
}

function New-ServiceRecord {
    param(
        [string]$Name,
        [object]$WmiEntry,
        [hashtable]$RegMap,
        [hashtable]$DepMaps
    )

    $reg = $RegMap[$Name]
    $wmiDepends = @(if ($DepMaps.DependsOn.ContainsKey($Name)) { $DepMaps.DependsOn[$Name] })
    $regDepends = @(if ($reg) { $reg.DependOnService })
    $allDepends = @(@($wmiDepends) + @($regDepends) | Where-Object { $_ } | Sort-Object -Unique)
    $dependents = @(if ($DepMaps.Dependents.ContainsKey($Name)) { $DepMaps.Dependents[$Name] | Sort-Object -Unique })

    $serviceType = if ($WmiEntry -and $WmiEntry.ServiceType -and $WmiEntry.ServiceType -ne 'Unknown') {
        $WmiEntry.ServiceType
    }
    elseif ($reg -and $null -ne $reg.Type) {
        Convert-RegServiceType $reg.Type
    }
    elseif ($WmiEntry) {
        $WmiEntry.ServiceType
    }
    else {
        $null
    }

    $startMode = if ($WmiEntry) {
        $WmiEntry.StartMode
    }
    elseif ($reg -and $null -ne $reg.Start -and $script:RegStartMap.ContainsKey([int]$reg.Start)) {
        $script:RegStartMap[[int]$reg.Start]
    }
    else {
        $null
    }

    $errorControl = if ($WmiEntry) {
        $WmiEntry.ErrorControl
    }
    elseif ($reg -and $null -ne $reg.ErrorControl -and $script:RegErrorControlMap.ContainsKey([int]$reg.ErrorControl)) {
        $script:RegErrorControlMap[[int]$reg.ErrorControl]
    }
    else {
        $null
    }

    $delayedAuto = if ($null -ne (Get-OptionalProperty $WmiEntry 'DelayedAutoStart')) {
        [bool]$WmiEntry.DelayedAutoStart
    }
    elseif ($reg -and $null -ne $reg.DelayedAutostart) {
        [bool]$reg.DelayedAutostart
    }
    else {
        $null
    }

    return [PSCustomObject]@{
        Name                    = $Name
        DisplayName             = if ($WmiEntry -and $WmiEntry.DisplayName) { $WmiEntry.DisplayName } elseif ($reg) { $reg.DisplayName } else { $null }
        Category                = Get-ServiceCategory -WmiEntry $WmiEntry -RegEntry $reg
        ServiceType             = $serviceType
        State                   = Get-OptionalProperty $WmiEntry 'State'
        Started                 = Get-OptionalProperty $WmiEntry 'Started'
        Status                  = Get-OptionalProperty $WmiEntry 'Status'
        StartMode               = $startMode
        DelayedAutoStart        = $delayedAuto
        ProcessId               = Get-OptionalProperty $WmiEntry 'ProcessId'
        PathName                = if ($WmiEntry -and $WmiEntry.PathName) { $WmiEntry.PathName } elseif ($reg) { $reg.ImagePath } else { $null }
        RegistryImagePath       = if ($reg) { $reg.ImagePath } else { $null }
        ServiceDll              = Resolve-ServiceDll -Name $Name -RegMap $RegMap
        StartName               = if ($WmiEntry -and $WmiEntry.StartName) { $WmiEntry.StartName } elseif ($reg) { $reg.ObjectName } else { $null }
        Description             = if ($WmiEntry -and $WmiEntry.Description) { $WmiEntry.Description } elseif ($reg) { $reg.Description } else { $null }
        LoadOrderGroup          = if ($reg) { $reg.Group } else { $null }
        ErrorControl            = $errorControl
        ExitCode                = Get-OptionalProperty $WmiEntry 'ExitCode'
        ServiceSpecificExitCode = Get-OptionalProperty $WmiEntry 'ServiceSpecificExitCode'
        DesktopInteract         = Get-OptionalProperty $WmiEntry 'DesktopInteract'
        AcceptStop              = Get-OptionalProperty $WmiEntry 'AcceptStop'
        AcceptPause             = Get-OptionalProperty $WmiEntry 'AcceptPause'
        DependsOn               = $allDepends
        DependOnGroup           = @(if ($reg) { $reg.DependOnGroup })
        DependentServices       = $dependents
        RequiredPrivileges      = @(if ($reg) { $reg.RequiredPrivileges })
        ServiceSidType          = if ($reg) { $reg.ServiceSidType } else { $null }
        LaunchProtected         = if ($reg) { $reg.LaunchProtected } else { $null }
        FailureCommand          = if ($reg) { $reg.FailureCommand } else { $null }
        SecuritySddl            = if ($reg) { $reg.SecuritySddl } else { $null }
        InWmi                   = ($null -ne $WmiEntry)
        InRegistry              = ($null -ne $reg)
    }
}

if (-not $OutputDir) {
    $baseDir = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
    $OutputDir = Join-Path -Path $baseDir -ChildPath 'output'
}

if (-not (Test-Path -LiteralPath $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

$wmiByName = [hashtable]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($svc in (Get-CimInstance -ClassName Win32_BaseService)) {
    $wmiByName[$svc.Name] = $svc
}

$depMaps = Get-DependencyMaps
$regMap = Get-RegistryServiceMap

# Include both SCM-enumerated services/drivers and any service/template entries present only in the Registry.
$allNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($name in $wmiByName.Keys) {
    [void]$allNames.Add($name)
}
foreach ($name in $regMap.Keys) {
    $reg = $regMap[$name]
    if ($null -ne $reg.Type -or $reg.ImagePath) {
        [void]$allNames.Add($name)
    }
}

$records = @(
    $allNames | Sort-Object | ForEach-Object {
        New-ServiceRecord -Name $_ -WmiEntry $wmiByName[$_] -RegMap $regMap -DepMaps $depMaps
    }
)

$timestamp = Get-Date
$payload = [PSCustomObject]@{
    ExportedAt   = $timestamp.ToString('o')
    ComputerName = $env:COMPUTERNAME
    TotalCount   = $records.Count
    Services     = $records
}

$outputFile = Join-Path -Path $OutputDir -ChildPath ("services_{0}.json" -f $timestamp.ToString('yyyyMMdd_HHmmss'))
$json = $payload | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText($outputFile, $json, [System.Text.UTF8Encoding]::new($false))

Write-Output "Exported $($records.Count) services to $outputFile"
