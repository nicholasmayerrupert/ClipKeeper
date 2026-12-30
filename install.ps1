# Builds ClipKeeper, installs it to %LOCALAPPDATA%\ClipKeeper and runs it at sign-in,
# relaunching it within a minute if it ever stops. Run from an administrator PowerShell.
# Run it again to update; settings and clips are kept.
$ErrorActionPreference = 'Stop'
$d = "$env:LOCALAPPDATA\ClipKeeper"; New-Item $d -ItemType Directory -Force | Out-Null
if (!(Test-Path "$d\ffmpeg.exe")) {
  $f = Get-Command ffmpeg -ErrorAction SilentlyContinue
  if (!$f) { throw 'ffmpeg 8.1 or newer is needed: winget install BtbN.FFmpeg.GPL.8.1' }
  Copy-Item $f.Source "$d\ffmpeg.exe"
}
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /o+ /platform:x64 /target:winexe "/out:$d\new.exe" '/r:System.Windows.Forms.dll,System.Drawing.dll,System.Core.dll' "$PSScriptRoot\ClipKeeper.cs"
if ($LASTEXITCODE) { throw 'build failed; the installed version was left alone' }

Stop-ScheduledTask ClipKeeper -ErrorAction SilentlyContinue
Get-Process ClipKeeper -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1
Move-Item "$d\new.exe" "$d\ClipKeeper.exe" -Force

$a = New-ScheduledTaskAction -Execute "$d\ClipKeeper.exe" -WorkingDirectory $d
$logon = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
$every = New-ScheduledTaskTrigger -Once -At (Get-Date).AddSeconds(5) -RepetitionInterval (New-TimeSpan -Minutes 1)
$logon.Repetition = $every.Repetition
$p = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest
$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -Priority 4
Register-ScheduledTask ClipKeeper -Action $a -Trigger $logon, $every -Principal $p -Settings $s -Force -Description 'Always-on replay buffer (ffmpeg).' | Out-Null
Start-ScheduledTask ClipKeeper

# Start menu entry: opens the settings of the running app.
$l = (New-Object -ComObject WScript.Shell).CreateShortcut("$env:APPDATA\Microsoft\Windows\Start Menu\Programs\ClipKeeper.lnk")
$l.TargetPath = "$d\ClipKeeper.exe"; $l.WorkingDirectory = $d; $l.Save()
