# ClipKeeper

An always-on replay buffer for Windows. ffmpeg records the main screen and sound all the time; Alt+F10 saves the last 20 minutes as an mp4. If ffmpeg dies or freezes, ClipKeeper starts it again, and it never stops trying.

It copies the screen through Windows and does not open, hook or inject into games.

## Install

Needs an NVIDIA graphics card and ffmpeg 8.1 or newer (`winget install BtbN.FFmpeg.GPL.8.1`). From an administrator PowerShell in this folder:

```
powershell -ExecutionPolicy Bypass -File install.ps1
```

This builds the app with the C# compiler that ships with Windows, installs it to `%LOCALAPPDATA%\ClipKeeper`, and starts it now and at every sign-in. Run it again to update.

## Use

- Alt+F10 saves a clip. The corner shows the save progress, then "Clip saved" with a second chime. If the app or PC stops mid-save, the save is finished at the next start.
- The dot in the top right corner is green while recording. You can turn it off in the overlay.
- Alt+Z opens and closes the overlay (also: double-click the tray dot): resolution, frame rate, bitrate, clip length, save folder, sound device, microphone, and separate volumes for the microphone and PC sound. The dot is green while recording and orange while restarting.
- The overlay and messages are ordinary windows on top of the game. They don't appear in recordings.
- Volume changes apply to what is recorded from then on. Video changes restart ffmpeg and skip about a second. A clip that spans a video change is saved as one file per setting.
- By default the microphone is recorded only while you hold `` ` ``.

## Files

In `%LOCALAPPDATA%\ClipKeeper`: `settings.txt` (edits apply within a second or two) and `clipkeeper.log` (look here first if something is wrong). Writing a number of seconds to `save.now` there saves a clip of that length.

The rolling buffer sits in a `buffer` folder next to where clips were first saved. Moving the clips folder leaves it there; change `buffer=` in `settings.txt` to move it.

## Uninstall

```
Stop-ScheduledTask ClipKeeper; Unregister-ScheduledTask ClipKeeper
```

Then delete `%LOCALAPPDATA%\ClipKeeper`, the `buffer` folder, and the ClipKeeper Start menu entry.
