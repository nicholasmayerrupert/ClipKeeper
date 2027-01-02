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

$off = (Get-ScheduledTask ClipKeeper -ErrorAction SilentlyContinue).State -eq 'Disabled'   # "Start with PC" was turned off: keep it off
Stop-ScheduledTask ClipKeeper -ErrorAction SilentlyContinue
Get-Process ClipKeeper -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1
Move-Item "$d\new.exe" "$d\ClipKeeper.exe" -Force

# The app makes its own startup task.
if ((Start-Process "$d\ClipKeeper.exe" '--startup on' -Wait -PassThru).ExitCode) { throw "could not create the startup task; see $d\clipkeeper.log" }
Remove-Item "$d\session.txt" -ErrorAction SilentlyContinue   # it may say to stay closed
Start-ScheduledTask ClipKeeper
if ($off) { Start-Sleep 2; Disable-ScheduledTask ClipKeeper | Out-Null }

# Start menu entry: opens the settings of the running app.
$l = (New-Object -ComObject WScript.Shell).CreateShortcut("$env:APPDATA\Microsoft\Windows\Start Menu\Programs\ClipKeeper.lnk")
$l.TargetPath = "$d\ClipKeeper.exe"; $l.WorkingDirectory = $d; $l.Save()
