<#
.SYNOPSIS
    Displays a system-wide popup dialog across all active Windows user sessions.

.DESCRIPTION
    Uses the Win32 Terminal Services API (WTSEnumerateSessions + WTSSendMessage) to
    display a topmost modal dialog box in every active interactive user session, even
    when invoked from a background process running as SYSTEM or a different
    Administrator account. Falls back to msg.exe * if WTSSendMessage fails.

.NOTES
    Assumes execution with Administrator privileges.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$Message,

    [Parameter()]
    [ValidateNotNullOrEmpty()]
    [string]$Title = 'ai-hids: Bezpečnostní upozornění',

    [Parameter()]
    [ValidateSet('Error', 'Warning', 'Info')]
    [string]$Severity = 'Error',

    [Parameter()]
    [ValidateRange(0, 86400)]
    [int]$TimeoutSeconds = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$wtsPopupCode = @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace AiHids
{
    public static class SessionPopup
    {
        private const int WtsActive = 0;
        private const int WtsConnected = 1;
        private const uint InvalidSessionId = 0xFFFFFFFF;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WTS_SESSION_INFO
        {
            public uint SessionID;
            public IntPtr pWinStationName;
            public int State;
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSEnumerateSessions(
            IntPtr hServer,
            int Reserved,
            int Version,
            out IntPtr ppSessionInfo,
            out int pCount);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr pMemory);

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSSendMessage(
            IntPtr hServer,
            uint SessionId,
            string pTitle,
            int TitleLength,
            string pMessage,
            int MessageLength,
            uint Style,
            int Timeout,
            out int pResponse,
            bool bWait);

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();

        public static uint[] GetTargetSessionIds()
        {
            var ids = new List<uint>();
            IntPtr pSessionInfo = IntPtr.Zero;
            int count = 0;

            if (WTSEnumerateSessions(IntPtr.Zero, 0, 1, out pSessionInfo, out count))
            {
                try
                {
                    int stride = Marshal.SizeOf(typeof(WTS_SESSION_INFO));
                    for (int i = 0; i < count; i++)
                    {
                        var info = (WTS_SESSION_INFO)Marshal.PtrToStructure(
                            IntPtr.Add(pSessionInfo, i * stride),
                            typeof(WTS_SESSION_INFO));

                        if (info.SessionID > 0 && (info.State == WtsActive || info.State == WtsConnected))
                        {
                            if (!ids.Contains(info.SessionID))
                            {
                                ids.Add(info.SessionID);
                            }
                        }
                    }
                }
                finally
                {
                    WTSFreeMemory(pSessionInfo);
                }
            }

            uint consoleId = WTSGetActiveConsoleSessionId();
            if (consoleId != InvalidSessionId && consoleId > 0 && !ids.Contains(consoleId))
            {
                ids.Add(consoleId);
            }

            return ids.ToArray();
        }

        public static void SendToSession(uint sessionId, string title, string message, uint style, int timeoutSeconds)
        {
            int titleBytes = Encoding.Unicode.GetByteCount(title);
            int messageBytes = Encoding.Unicode.GetByteCount(message);
            int response;

            // bWait=false prevents blocking background callers while keeping the dialog open until dismissed.
            if (!WTSSendMessage(IntPtr.Zero, sessionId, title, titleBytes, message, messageBytes, style, timeoutSeconds, out response, false))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }
}
'@

if (-not ([System.Management.Automation.PSTypeName]'AiHids.SessionPopup').Type) {
    Add-Type -TypeDefinition $wtsPopupCode -Language CSharp
}

$severityIcons = @{
    Error   = 0x00000010
    Warning = 0x00000030
    Info    = 0x00000040
}

# MB_OK (0x0) | icon | MB_SYSTEMMODAL (0x1000) | MB_SETFOREGROUND (0x10000) | MB_TOPMOST (0x40000)
$style = [uint32]($severityIcons[$Severity] -bor 0x00001000 -bor 0x00010000 -bor 0x00040000)

$targetSessions = @([AiHids.SessionPopup]::GetTargetSessionIds())
$delivered = 0
$errors = [System.Collections.Generic.List[string]]::new()

foreach ($sessionId in $targetSessions) {
    if ($PSCmdlet.ShouldProcess("Session $sessionId", "Show WTS popup '$Title'")) {
        try {
            [AiHids.SessionPopup]::SendToSession($sessionId, $Title, $Message, $style, $TimeoutSeconds)
            $delivered++
        }
        catch {
            $errors.Add("Session ${sessionId}: $($_.Exception.Message)")
        }
    }
    else {
        $delivered++
    }
}

if ($delivered -eq 0) {
    $msgExe = Get-Command -Name 'msg.exe' -ErrorAction SilentlyContinue
    if ($msgExe) {
        if ($PSCmdlet.ShouldProcess('All sessions (*)', "Run msg.exe fallback for '$Title'")) {
            $msgBody = "$Title`r`n`r`n$Message"
            & $msgExe.Source '*' "/TIME:$TimeoutSeconds" $msgBody
            if ($LASTEXITCODE -eq 0) {
                $delivered++
            }
            else {
                $errors.Add("msg.exe exited with code $LASTEXITCODE")
            }
        }
        else {
            $delivered++
        }
    }
}

if ($delivered -eq 0) {
    $details = if ($errors.Count -gt 0) { $errors -join '; ' } else { 'No active interactive sessions found.' }
    throw "Failed to display system-wide alert popup: $details"
}

Write-Output "Alert popup dispatched to $delivered target(s)."
