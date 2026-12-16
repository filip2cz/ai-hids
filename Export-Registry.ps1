<#
.SYNOPSIS
    Exports a complete snapshot of the Windows Registry to JSON Lines (.jsonl).

.DESCRIPTION
    Streams all keys and values across HKLM, HKCU, HKU, HKCR, and HKCC (64-bit native
    registry view) into a UTF-8 JSONL file in the output directory, writing one JSON
    object per registry key to keep memory usage low and support multi-hundred-MB exports.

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

$exporterCode = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace AiHids
{
    public sealed class RegistryExportStats
    {
        public long KeyCount;
        public long ValueCount;
        public long DeniedCount;
    }

    public static class FastRegistryExporter
    {
        private const int MaxRegistryDepth = 512;

        private struct KeyNode
        {
            public RegistryKey Key;
            public int Depth;

            public KeyNode(RegistryKey key, int depth)
            {
                Key = key;
                Depth = depth;
            }
        }

        private static void WriteJsonString(StringBuilder sb, string value)
        {
            sb.Append('"');
            if (value != null)
            {
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    switch (c)
                    {
                        case '"':  sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < ' ')
                            {
                                sb.Append("\\u");
                                sb.Append(((int)c).ToString("x4"));
                            }
                            else
                            {
                                sb.Append(c);
                            }
                            break;
                    }
                }
            }
            sb.Append('"');
        }

        private static void WriteValueData(StringBuilder sb, RegistryValueKind kind, object raw)
        {
            if (raw == null)
            {
                sb.Append("null");
                return;
            }

            byte[] bytes = raw as byte[];
            if (bytes != null)
            {
                sb.Append('"');
                sb.Append(Convert.ToBase64String(bytes));
                sb.Append('"');
                return;
            }

            string[] multi = raw as string[];
            if (multi != null)
            {
                sb.Append('[');
                for (int i = 0; i < multi.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteJsonString(sb, multi[i]);
                }
                sb.Append(']');
                return;
            }

            if (kind == RegistryValueKind.DWord && raw is int)
            {
                sb.Append(unchecked((uint)(int)raw));
                return;
            }

            if (kind == RegistryValueKind.QWord && raw is long)
            {
                sb.Append(unchecked((ulong)(long)raw));
                return;
            }

            WriteJsonString(sb, raw.ToString());
        }

        private static void WriteDeniedRecord(StringBuilder sb, StreamWriter writer, string hiveName, string fullPath)
        {
            sb.Clear();
            sb.Append("{\"Hive\":");
            WriteJsonString(sb, hiveName);
            sb.Append(",\"Path\":");
            WriteJsonString(sb, fullPath);
            sb.Append(",\"AccessDenied\":true,\"Values\":[]}");
            writer.WriteLine(sb.ToString());
        }

        public static RegistryExportStats ExportHive(RegistryHive hive, string hiveName, StreamWriter writer)
        {
            var stats = new RegistryExportStats();
            var stack = new Stack<KeyNode>();
            var sb = new StringBuilder(4096);

            try
            {
                RegistryKey root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                stack.Push(new KeyNode(root, 0));
            }
            catch
            {
                stats.DeniedCount++;
                WriteDeniedRecord(sb, writer, hiveName, hiveName);
                return stats;
            }

            while (stack.Count > 0)
            {
                KeyNode node = stack.Pop();
                RegistryKey key = node.Key;

                try
                {
                    stats.KeyCount++;
                    string keyPath = key.Name;

                    sb.Clear();
                    sb.Append("{\"Hive\":");
                    WriteJsonString(sb, hiveName);
                    sb.Append(",\"Path\":");
                    WriteJsonString(sb, keyPath);

                    bool keyDenied = false;
                    string[] valueNames = new string[0];
                    try
                    {
                        valueNames = key.GetValueNames();
                    }
                    catch
                    {
                        keyDenied = true;
                        stats.DeniedCount++;
                    }

                    string[] subNames = new string[0];
                    try
                    {
                        subNames = key.GetSubKeyNames();
                    }
                    catch
                    {
                        if (!keyDenied)
                        {
                            keyDenied = true;
                            stats.DeniedCount++;
                        }
                    }

                    if (keyDenied)
                    {
                        sb.Append(",\"AccessDenied\":true");
                    }

                    sb.Append(",\"Values\":[");
                    bool firstVal = true;
                    for (int i = 0; i < valueNames.Length; i++)
                    {
                        string vn = valueNames[i];
                        try
                        {
                            RegistryValueKind kind = key.GetValueKind(vn);
                            object raw = key.GetValue(vn, null, RegistryValueOptions.DoNotExpandEnvironmentNames);

                            if (!firstVal) sb.Append(',');
                            firstVal = false;

                            sb.Append("{\"Name\":");
                            WriteJsonString(sb, vn);
                            sb.Append(",\"Type\":");
                            WriteJsonString(sb, kind.ToString());
                            sb.Append(",\"Data\":");
                            WriteValueData(sb, kind, raw);
                            sb.Append('}');
                            stats.ValueCount++;
                        }
                        catch
                        {
                            // Skip individual unreadable values while preserving the rest of the key.
                        }
                    }
                    sb.Append("]}");
                    writer.WriteLine(sb.ToString());

                    if (node.Depth < MaxRegistryDepth)
                    {
                        for (int i = subNames.Length - 1; i >= 0; i--)
                        {
                            string subName = subNames[i];
                            try
                            {
                                RegistryKey subKey = key.OpenSubKey(subName, false);
                                if (subKey != null)
                                {
                                    stack.Push(new KeyNode(subKey, node.Depth + 1));
                                }
                            }
                            catch
                            {
                                stats.DeniedCount++;
                                WriteDeniedRecord(sb, writer, hiveName, keyPath + "\\" + subName);
                            }
                        }
                    }
                }
                finally
                {
                    key.Dispose();
                }
            }

            return stats;
        }
    }
}
'@

if (-not ([System.Management.Automation.PSTypeName]'AiHids.FastRegistryExporter').Type) {
    Add-Type -TypeDefinition $exporterCode -Language CSharp
}

if (-not $OutputDir) {
    $baseDir = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
    $OutputDir = Join-Path -Path $baseDir -ChildPath 'output'
}

if (-not (Test-Path -LiteralPath $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

$hives = @(
    @{ Enum = [Microsoft.Win32.RegistryHive]::LocalMachine;  Name = 'HKLM' }
    @{ Enum = [Microsoft.Win32.RegistryHive]::CurrentUser;   Name = 'HKCU' }
    @{ Enum = [Microsoft.Win32.RegistryHive]::Users;         Name = 'HKU'  }
    @{ Enum = [Microsoft.Win32.RegistryHive]::ClassesRoot;   Name = 'HKCR' }
    @{ Enum = [Microsoft.Win32.RegistryHive]::CurrentConfig; Name = 'HKCC' }
)

$timestamp = Get-Date
$outputFile = Join-Path -Path $OutputDir -ChildPath ("registry_{0}.jsonl" -f $timestamp.ToString('yyyyMMdd_HHmmss'))

$totalKeys = 0L
$totalValues = 0L
$totalDenied = 0L

$writer = [System.IO.StreamWriter]::new($outputFile, $false, [System.Text.UTF8Encoding]::new($false), 131072)
try {
    foreach ($hive in $hives) {
        $stats = [AiHids.FastRegistryExporter]::ExportHive($hive.Enum, $hive.Name, $writer)
        $totalKeys += $stats.KeyCount
        $totalValues += $stats.ValueCount
        $totalDenied += $stats.DeniedCount
    }
}
finally {
    $writer.Dispose()
}

Write-Output "Exported $totalKeys registry keys ($totalValues values, $totalDenied access-denied entries) to $outputFile"
