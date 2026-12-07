# ONVIF Device Manager (ODM) 2.7 - with H.265 and recording

ODM finds the ONVIF cameras on your network and lets you watch and configure
them: live video, video encoder settings, imaging, network, users, PTZ, events
and more. It was written by Synesis and last released as version 2.2.250
([SourceForge](https://sourceforge.net/projects/onvifdm/)), at a time when
cameras streamed H.264. It can't play the H.265 streams most cameras use
today.

This is that ODM, brought up to date:

- **Recording (DVR, new in 2.7).** Tick "Record this camera" on a camera's new
  **Recording** page and the ODM Recorder service records it around the clock,
  whether ODM is open or not. Recordings are kept for the number of days you
  choose, and the oldest go first when the drive gets full. The same page plays
  them back on a timeline with pause, seek, speed, frame step and export of a
  clip. See [Recording](#recording) below.
- **H.265 video.** The player was rewritten on a current FFmpeg (7.0.1), which
  receives the camera's RTSP stream (UDP, TCP or tunneled through HTTP) and
  decodes H.265, H.264, MJPEG and MPEG-4. The old live555 library and the 2013
  FFmpeg are gone.
- **What's playing, on the video.** The codec and size of the stream, as the
  decoder sees it (for example `H.265  2560x1440`), at the top right of the
  video.
- **Full screen.** Double-click the video, or press F11, to fill the screen with
  it; Esc, F11 or another double-click goes back.
- **Camera audio.** When the stream has sound (G.711 µ-law or A-law, G.726,
  AAC, Opus, L16 or MP3), it plays along with the video. A speaker button, a
  volume slider and the audio codec sit at the bottom center of the video; every
  video starts muted, and the volume you pick is kept until ODM closes. A
  stream without sound says "No audio". Tested with G.711 A-law cameras.
- **Push-to-talk (experimental).** Hold the Talk button to speak through the
  camera's speaker with your PC's microphone. ODM tries the standard ONVIF
  audio backchannel first, then the local web interface HiChip/CamHi cameras
  use. When a camera has neither, the button is dimmed and its tooltip says
  why. The ONVIF path has only been tested against simulated cameras, and the
  HiChip path hasn't worked on every HiChip camera yet. Attempts and failures
  are logged to `talk.log`, beside `player.log`.
- **Reconnects by itself.** When a camera stops sending video for 10 seconds
  (it rebooted, dropped off Wi-Fi, or ended the session), the video shows NO
  SIGNAL and ODM opens the stream again: after 2 seconds, then 4, 8, 16, 32,
  and every 60 seconds after that until the camera is back. It stops trying if
  the camera refuses the login, so as not to lock the account.
- **A log of dropouts.** Each stream's dropouts and reconnects are written,
  one line each, to `%LOCALAPPDATA%\Onvif Device Manager\logs\player.log`,
  so you can tell a camera that keeps restarting (it stops answering) from a
  network hiccup (it answers at once). No passwords are written to it.
- **Ignores bad camera addresses.** An announced address with port 0 can no
  longer replace a camera's working address. Announcements and address changes
  are logged to `discovery.log`, beside `player.log`.
- **Better discovery.** Some cameras never answer the network-wide discovery
  probe, only one sent straight to them. After the usual probe, ODM now also
  probes every address of your local network directly, so those cameras show
  up too (local networks of up to 1024 addresses).
- **H.265 encoder settings.** The original ONVIF media service has no H.265, so
  H.265 cameras report "H264" there. When a camera also offers the newer Media2
  service, the Video streaming page now uses it: it shows the real encoding,
  lists H.265 next to H.264 with each encoding's resolutions, and Apply changes
  the encoding, resolution, frame rate, bitrate, quality and GOV length. Media2
  can't set an encoding interval, so that slider stays at 1. Settings
  ODM doesn't show (multicast, session timeout) are sent back to the camera
  unchanged. Media2 lookups, changes and errors are logged to `media2.log`,
  beside `player.log`.
- **Safe encoder settings without Media2.** For a camera without Media2 (or
  whose Media2 doesn't answer properly), the page works as before through the
  original service. When the encoding it reports isn't what the camera actually
  streams, the page says so and turns Apply off, instead of sending the camera
  the wrong encoding. Change such a camera's encoding in its own web page.
- **Builds with today's tools:** Visual Studio 2019, .NET Framework 4.8, 64-bit.

![ODM 2.6.1 playing an H.265 camera with audio on: the volume slider, the G.711 A-law 8 kHz codec label and the Talk button sit at the bottom center of the video](docs/screenshot.jpg)

## Why this fork?

There are now three ODMs: the original 2.2.250 on SourceForge, which can't play
H.265; the [Apra Labs fork](https://github.com/Apra-Labs/ONVIF-Device-Manager),
which added H.265 in April 2026; and this one. Here is what this one does
differently (as of December 2026):

- **One video engine, no live555.** FFmpeg both receives the RTSP stream and
  decodes it. The 2013 live555 library isn't patched here, it's gone, so there
  is less old native code in the program and only one network stack for video.
- **Small.** The installer is 11 MB; Apra's v3.1.0 installer is 63 MB.
- **The newer features are in the release you download.** Direct discovery
  probes, full screen, the codec overlay and reconnecting after a stall were
  written here first and later contributed to Apra's project, where they were
  merged into its development branch in October 2026. Apra's latest release
  (v3.1.0, April 2026) came out before them; here they're in the installer.
- **Only here:** the port-0 address guard with `discovery.log`, the dropout log
  `player.log`, and settings kept in your user profile instead of the program
  folder.
- **Both have Media2 for H.265 encoder settings** (since 2.5 here), written
  separately.
- **Audio** Since 2.6.0, there has been audio output with volume and mute
  controls plus the ability to use your PC's microphone in push-to-talk mode.
- **Recording (DVR)** Since 2.7.0, a Windows service records your cameras
  around the clock, with or without ODM open, deletes old recordings by age and
  free space, and plays them back in ODM on a timeline with export of clips.
  Neither the original ODM nor Apra's fork (as of v3.1.0) has a recorder like
  it. See [Recording](#recording).

Apra's fork has things this one doesn't: HTTPS/TLS and RTSPS cameras, several
saved logins, and a code-signed installer. If you need those, use theirs.

## Installing

Download `ODM-2.7.1-setup.exe` from the [Releases](../../releases) page and run
it. It needs 64-bit Windows 10 or 11 with .NET Framework 4.8 (part of Windows
10 since the May 2019 update, and of Windows 11). Everything else, including
FFmpeg and the Visual C++ runtime, comes with it.

The installer isn't code-signed, so Windows SmartScreen may warn about it the
first time: choose **More info**, then **Run anyway**.

ODM runs as administrator (as the original did: discovery needs it), so Windows
asks for permission each time it starts.

The installer also sets up the ODM Recorder service (it records nothing until
you turn recording on for a camera). Uninstalling ODM removes the service and
leaves your recordings where they are.

If a camera doesn't show up, add it by hand with **Add** at the bottom of the
device list: its address, e.g. `http://192.168.1.20:8080/onvif/device_service`.

## Recording

Open a camera, click **Recording** (under Live video and Video streaming) and
tick **Record this camera**. The ODM Recorder, a Windows service, then records
that camera's stream as it arrives (no re-encoding, so the files are as sharp
as the camera's stream and recording takes very little CPU), with its sound.
It starts with Windows, reconnects by itself when a camera drops out, and keeps
recording when ODM is closed or nobody is logged in.

![The Recording page in ODM 2.7.1: the Record this camera box, keep-recordings choice and status at the top, the recorded video, and below it the day timeline with the recorded span shaded, the playback buttons (10 s back, Pause, 10 s ahead, Next frame, Speed), zoom, Mark start, Mark end, Export and Open folder](docs/recording.jpg)

- **Files.** One Matroska (`.mkv`) file every 15 minutes (or 5 to 60: your
  choice), in `C:\ODM Recordings\<camera>\<date>\`, named by the local time
  they cover, for example `140544-0700_140948-0700.mkv`. Any player that reads
  MKV (VLC, for one) plays them.
- **How long they're kept.** Per camera, 1 day to a year, or until space runs
  low. Whatever the setting, the oldest recordings are deleted when the drive's
  free space drops below a floor you set (10% unless you change it).
- **Playback.** The Recording page lists the days recorded and shows the
  chosen day as a timeline: recorded spans shaded, gaps empty, zoom from 24
  hours down to 15 minutes. Click or drag on it to go anywhere; play/pause,
  10 seconds back or ahead, next frame and speeds from ¼× to 16× (sound plays
  at 1×). Playing today's recording, it keeps up as the recorder writes.
- **Export.** Mark a start and an end, then **Export...** saves that part as a
  single `.mkv` clip, copied without re-encoding.
- **Network drives (SMB shares).** The recordings folder can be a Windows/SMB network share on a NAS, router or another PC, such as
  `\\nas\video\ODM`, with the NAS's user name and password if it needs one. A
  drive letter mapped to a share is changed to its `\\server\share` path, since
  the service can't see your mapped drives. This is supported but hasn't been
  tested with a NAS yet: reports are welcome.
- **Your camera logins.** The service needs the camera's password to record
  it; it is stored encrypted with Windows' machine-level protection (DPAPI) in
  `C:\ProgramData\ODM Recorder\recorder.ini`, which only administrators and the
  service can open. The service's log, `recorder.log` beside it, has no
  passwords in it.

Some cameras serve only one or two viewers at a time. If live video shows NO
SIGNAL while the camera is being recorded, another viewer may be holding its
other connection (try closing it).

## Building

Visual Studio 2019 (or later, with the v142 tools) with the .NET desktop, C++
desktop, C++/CLI and F# components:

```
msbuild odm.vc110.sln /m /p:Configuration=Release /p:Platform=x64
```

The program is `odm\odm.ui.app\bin\Release\x64\odm.exe`, with the recorder,
`odm-recorder.exe`, beside it. `libs/ffmpeg` has FFmpeg's headers and export
definitions; the DLLs are built from the
[FFmpeg 7.0.1 release](https://ffmpeg.org/releases/ffmpeg-7.0.1.tar.xz) with
[tools/build-ffmpeg.sh](tools/build-ffmpeg.sh) (recording needs its Matroska
and file options).

The installer is made with [Inno Setup 6](https://jrsoftware.org/isinfo.php):

```
iscc installer\odm.iss
```

`tools/rtsp_codec.py` shows which codecs a camera's RTSP stream uses (it asks
for the camera's login itself), handy for checking what a camera really sends.

## License

ODM is free software under the GNU General Public License version 2: see
[LICENSE](LICENSE). The original ODM is © Synesis 2010-2013; the H.265 update
and the other changes here are under the same license.

It includes [FFmpeg](https://ffmpeg.org/) 7.0.1, built as LGPL 2.1 or later
(see [libs/ffmpeg/COPYING.LGPLv2.1](libs/ffmpeg/COPYING.LGPLv2.1); the build
configuration is in [tools/build-ffmpeg.sh](tools/build-ffmpeg.sh)), FSharp.Core
(MIT), Reactive Extensions (Apache 2.0), Prism, Unity and the WPF Toolkit
(Ms-PL), and the Bouncy Castle C# crypto library (MIT).
