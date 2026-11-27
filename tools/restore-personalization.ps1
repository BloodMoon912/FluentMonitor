<#
.SYNOPSIS
Restores the three personalization values the theme measurements change.

.DESCRIPTION
The Mica measurements have to flip AppsUseLightTheme / SystemUsesLightTheme / EnableTransparency,
which are user settings. A crashed run must not be able to leave them changed, so the values are
backed up to a file before the first change and put back from that file afterwards - never from
values retyped by hand, and never from the current state (that would restore the wrong thing).

The backup lives under artifacts/ and is deliberately not committed: it describes one machine.

.PARAMETER Backup
Backup file written by the measuring script. Default artifacts/personalization-backup.json.
#>
param(
    [string] $Backup = (Join-Path $PSScriptRoot '..\artifacts\personalization-backup.json')
)

$ErrorActionPreference = 'Stop'
$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize'

if (-not (Test-Path -LiteralPath $Backup)) {
    Write-Error ('no backup at ' + $Backup + ' - run the measuring script first, it writes one before the first change')
    exit 1
}

$saved = Get-Content -LiteralPath $Backup -Raw | ConvertFrom-Json
$names = @('AppsUseLightTheme', 'SystemUsesLightTheme', 'EnableTransparency')

Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class FmThemeBroadcast {
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam,
        uint flags, uint timeout, out UIntPtr result);
    public static void Broadcast(string setting) {
        UIntPtr result;
        SendMessageTimeout(new IntPtr(0xffff), 0x001A, UIntPtr.Zero, setting, 0x0002, 5000, out result);
    }
}
'@

foreach ($name in $names) {
    $value = $saved.$name
    if ($null -eq $value) { continue }
    Set-ItemProperty -LiteralPath $key -Name $name -Value ([int]$value) -Type DWord
}
[FmThemeBroadcast]::Broadcast('ImmersiveColorSet')
Start-Sleep -Seconds 2

$ok = $true
foreach ($name in $names) {
    $want = $saved.$name
    $now = (Get-ItemProperty -LiteralPath $key -Name $name).$name
    $state = if ($now -eq $want) { 'ok' } else { $ok = $false; 'MISMATCH' }
    Write-Host ('{0}: wanted {1} now {2} {3}' -f $name, $want, $now, $state)
}

if ($ok) { Write-Host 'personalization restored' } else { Write-Host 'personalization NOT fully restored'; exit 1 }
