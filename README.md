# ClipKeeper

An always-on replay buffer for Windows. ffmpeg records your screens and sound all the time; Alt+F10 saves the last 20 minutes (or any length from 10 seconds to 2 hours) as an mp4 per screen. If ffmpeg dies or freezes, ClipKeeper starts it again, and it never stops trying.

It copies the screen through Windows and does not open, hook or inject into games.

## Install

1. Download [**ClipKeeper-Setup.exe**](https://github.com/nicholasmayerrupert/ClipKeeper/releases/latest/download/ClipKeeper-Setup.exe) and open it.
2. If Windows says it protected your PC, click "More info", then "Run anyway". It says that because the file isn't signed.
3. Click Install, and Yes when Windows asks for permission.

That's all. ClipKeeper is now recording, and starts with your PC. Press Alt+F10 to save a clip and Alt+Z for the menu. Clips go to `Videos\ClipKeeper`.

Needs 64-bit Windows 11. An NVIDIA graphics card is best; without one the processor does the work, which can slow games down. Everything else is included.

## Use

- Alt+F10 saves a clip. The corner shows the save progress, then "Clip saved" with a second chime. If the app or PC stops mid-save, the save is finished at the next start.
- The dot in the top right corner is green while recording. In the overlay you can turn off the dot, or show only problems; the sounds stay.
- Alt+Z opens and closes the overlay (also: double-click the tray dot): resolution of each screen, encoder, frame rate, quality, clip length, save folder, buffer in memory or on disk, buffer folder, start with PC, sound device, microphone, and separate volumes for the microphone and PC sound. The dot is green while recording and orange while restarting.
- **Turn recording off and on** at the top of the overlay or in the tray menu. Off also lets go of the microphone. It stays off after a restart, with a reminder when ClipKeeper starts.
- **Exit ClipKeeper** is at the bottom of the overlay and in the tray menu. A clip being saved is finished first. ClipKeeper then stays closed until you open it from the Start menu or sign in to Windows again. Closing the overlay with the cross or Esc only hides it.
- "Open last clip" plays the newest clip.
- Every screen is recorded at its full size unless you pick a smaller one, or Off, in its row in the overlay. The sizes always have the screen's own shape, so there are no black bars or stretching. Each one gets its own video, such as `Clip 2026-12-31 16.27.11 main.mp4` and `... left.mp4`, with the same sound and start time so they line up in an editor. Changing one screen doesn't interrupt the others, and a screen you plug in later is recorded too.
- The overlay and messages are ordinary windows on top of the game. They don't appear in recordings.
- Clips have three sound tracks: Mix (what players play), PC and Mic. Editors that support several tracks show all three, so you can turn the microphone down or remove it afterwards. The volume settings only affect the mix; the other two keep their original volume.
- If the microphone is muted in Windows, unplugged, not working or completely silent, or the PC sound can't be recorded, a message says so and the tray dot turns orange.
- Volume changes apply to what is recorded from then on. Video changes restart ffmpeg and skip about a second. A clip that spans a video change is saved as one file per setting.
- Quality sets the bitrate of every screen from its size, frame rate and encoder. 100% looks good; the overlay shows the Mbps it comes to.
- Encoders: H.264, HEVC and AV1 run on the NVIDIA card; Software (x264) runs on the processor and may slow games down. H.264 plays everywhere. HEVC and AV1 look as good at a lower bitrate, but some apps can't play them. AV1 needs an RTX 40 series card or newer. Encoders your PC doesn't have are greyed out.
- Drag the length slider, or type an exact time next to it: `7:30`, `12` (minutes) or `45s`. Clips can come out up to about 2 seconds longer.
- Keeping the buffer in memory means nothing is written to disk until you save. It's lost if ClipKeeper or the PC stops. It may use up to half of the PC's memory; a longer buffer goes to disk instead.
- "Start with PC" starts ClipKeeper when you sign in. "After a crash: Start again" brings it back within a minute if it stops by itself.
- While Windows is locked or the display is off there is nothing to record, so ClipKeeper waits and carries on when you are back.
- ClipKeeper looks for a new version on GitHub once a day (`updates=0` in `settings.txt` turns that off). If there is one, the bottom of the overlay says so; click it and ClipKeeper downloads it, checks it and restarts. If the new version doesn't start recording, the old one is put back. Nothing is installed without that click.
- By default the microphone is recorded only while you hold `` ` ``.

## When the disk gets full

- ClipKeeper warns when there is room for fewer than 3 more clips.
- If a clip doesn't fit, its footage is kept and the clip is saved as soon as there is room, or when you pick a clips folder on another drive.
- With less than 1 GB free on the buffer's drive, the oldest part of the buffer is deleted early, so clips get shorter. With less than 300 MB free even then, recording stops, and starts again by itself when there is room.
- Saved clips are never deleted. The overlay shows how much space they take.

## Files

Next to the app (`%LOCALAPPDATA%\ClipKeeper`): `settings.txt` (edits apply within a second or two) and `clipkeeper.log` (look here first if something is wrong). Writing a number of seconds to `save.now` there saves a clip of that length.

The rolling buffer sits in a `buffer` folder inside the clips folder, unless you choose another place for it in the overlay. After a move, footage in the old folder still counts for saves until it is too old, and then the old folder is removed.

## Uninstall

In Windows Settings, go to Apps > Installed apps, and uninstall ClipKeeper. Your clips are kept.

## Build it yourself

`install.ps1`, run from an administrator PowerShell, builds the app with the C# compiler that ships with Windows, installs it to `%LOCALAPPDATA%\ClipKeeper` and starts it. It needs ffmpeg 8.1 or newer (`winget install BtbN.FFmpeg.GPL.8.1`). `setup.iss` makes the installer with [Inno Setup](https://jrsoftware.org/isinfo.php) 7.

## ffmpeg

The installer includes an unmodified [ffmpeg](https://ffmpeg.org) built by [BtbN](https://github.com/BtbN/FFmpeg-Builds), under the GNU GPL version 3. Its source code is [here](https://github.com/nicholasmayerrupert/ClipKeeper/releases/tag/ffmpeg-8.1.2). ClipKeeper runs it as a separate program.
