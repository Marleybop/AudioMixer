# Changelog

What changed in each release of AudioMixer. Versions follow [semantic versioning](https://semver.org/); while it's 0.x, a minor
version can change how things work.

## [Unreleased]

### Added
- **Clock** for the base station screen: the time and date, 12- or 24-hour (or as Windows is set), with seconds if you want them. It
  also takes a turn in "Take turns".
- **A log** in `%LOCALAPPDATA%\AudioMixer\logs`, so problems (the base station dropping out, the weather or the screen failing) leave a
  trace instead of vanishing. A message that repeats is written once a minute.
- **AudioMixer's own audio engine** (preview, off by default; Settings → Audio engine). It plays Game, Chat, Media, Aux and the
  mic itself instead of Sonar's APO, in about 49 ms (Sonar takes about 41 ms on Game and 90 ms on Chat). It includes:
  - the EQ and the bass, voice and treble boosts (measured against Sonar's to match);
  - smart volume;
  - spatial audio with Steam Audio;
  - for the mic and Chat: AI noise cancelling (DeepFilterNet 3), noise gate, compressor and Windows' echo cancelling.

  Windows' volume and mute on each channel still work. When AudioMixer closes, crashes or switches back, every channel and
  the mic's processing go back to Sonar.
- `tools/build-native.ps1` builds the noise cancelling from source and fetches Steam Audio (both optional). Releases ship
  them next to `AudioMixer.exe`.
- CLI commands to check the engine: `engine`, `latency`, `eq-compare`, `mic-check`, `volume-check`, `denoise`, `meter`.
- **AudioMixer's own virtual audio driver** (in development, `driver/`, MS-PL): Game, Chat, Media and Aux playback devices in
  7.1, plus a Mic Feed playback device joined inside the driver to a Microphone recording device. Not signed yet, so it
  only installs with test signing on; it's the step to running with no SteelSeries software at all.
- `cable-check` CLI command: plays a tone into one device and checks it comes out of another (or its loopback) on the right
  channel, at the right level, with no gaps, and how late.

### Changed
- **AudioMixer's own engine runs as its own process** (`AudioMixer.Engine.exe`, next to `AudioMixer.exe`), so nothing else in
  the app can stall or crash the sound.
  - If the engine crashes or stops responding for half a second, Sonar takes the channels back straight away (within 82 ms
    of a crash in 200 tries) and a new engine starts. It gets the channels back after 5 s without trouble. After 3 failures
    in 10 minutes, Sonar keeps them and AudioMixer says so.
  - If AudioMixer itself crashes, the engine gives the channels back to Sonar and stops. After a crash or a reboot, the next
    start does the same before anything else, so sound is never left going nowhere.
  - Taking the channels from Sonar no longer leaves a moment of silence: the engine starts before Sonar lets go.
- **Per-app routing**, the way Sonar does it: send any app with sound open to Game, Chat, Media or Aux, or back to the default
  (Game). Windows remembers it per program. Apps that pick their own output (like Discord), or only switch when they restart
  their sound, are flagged instead of reported as moved. In the Mixer each channel shows its apps by icon: click one to pick
  its channel, or drag it to another channel. The `apps` and `route` CLI commands do the same.
- `crashtest` CLI command: kills and freezes the engine and kills its host, timing how fast Sonar gets the channels back.
  `routing` shows where Sonar is sending each channel.

### Fixed
- **Crackling in AudioMixer's own engine.** It came in bursts of 10 ms dropouts about every 2.5 s, after minutes of clean sound.
  - Cause: the engine read each channel's buffer level at a moment that depended on when capture and playback woke up. As that
    timing slowly shifted, its clock correction wound up to its limit and drained the buffer. Every time it ran dry it cut the
    sound hard.
  - Now it judges the level from when each packet arrived, so the timing no longer matters. The clock correction is damped and
    can't wind up. The safety margin grows by however late a packet actually came and shrinks only when it isn't needed. Running
    dry, catching up, or an app going quiet fades instead of cutting.
  - Measured on the headset: 325–520 clicks in 10 minutes before, 0 after. Latency is 49 ms on Game and Chat.
- Nothing was routed through AudioMixer after GG was quit from its tray icon: GG turns all of Sonar's devices off in Windows when
  it quits that way, and AudioMixer only used devices that were already on. It now turns Game, Chat, Mic (and Media and Aux while
  they're in the mixer) back on by itself.
- Setting up the CPU temperature reader again (e.g. after updating AudioMixer) could crash and leave the reader broken, because
  AudioMixer restarted the old reader while its files were being replaced. Setup now pauses the reader's task first, and reports a
  failure instead of crashing.
- **Security:** the CPU temperature setup, which runs as administrator, wrote its scheduled-task file to your Temp folder before
  registering it, so another program running as you could have swapped the file and had its own command run as administrator. The
  file now goes in the admin-only install folder.
- The window could stall on base station changes and EQ drags: every write to the base station waited out the device's gap
  between commands on the calling thread. Writes now go through one background queue, in order. A hung call into Sonar's audio
  engine now gives up after 2 seconds instead of freezing the window.
- A base station reply could be missed when two reads of the same thing overlapped, so a read timed out with the answer already
  there.
- **No sound after a device got a new id:** Windows sometimes gives a device a new id (a driver reinstall or a replacement
  unit). AudioMixer then found none of your preferred outputs and routed nothing. A remembered device whose id is gone is now
  found by its name, as long as only one device has that name.
- Saving settings rebuilt them from what the window shows, so any setting the window doesn't show was reset. It now changes only
  what the window edits.

## [0.1.0] - 2026-10-19

The first release: everything I use day to day in place of the GG and Sonar apps, on my Arctis Nova Pro Wireless.

### Added
- **Channels:** Game, Chat, Media, Aux and Mic on Sonar's virtual devices, each with a level bar and mute, and each able to play on its
  own device or follow the priority list. Media and Aux can be added to or removed from the mixer.
- **ChatMix:** the base station dial balances Game against Chat, as in Sonar.
- **EQ and effects per channel**, the same as Sonar's, with Sonar's preset library and my own saved presets.
- **Device priority and blocklist:** the headset while it's on, then the next device in the list; blocked devices (like a controller's
  speaker and mic) stay disabled.
- **Mic bridge:** the headset mic goes to "Sonar - Microphone" for Discord and games.
- **Headset settings:** base station EQ, sidetone, mic volume, line out and stream mix, brightness, mute light, Bluetooth, sleep and
  dim timers, battery and firmware. Every change is read back from the base station before it's saved there.
- **Base station screen:** the normal display, off, a battery and mic widget, PC stats (CPU and GPU load and temperature, RAM, VRAM),
  the weather for my town with animated snow, rain, fog, lightning or stars, all three taking turns, or my own pictures and GIFs. It can
  sleep after a while with no keyboard, mouse or dial use.
- **Optional CPU temperature**, with the free PawnIO driver and one admin prompt (see the README).
- **Works without the GG app running**, and falls back to the Sonar engine in the driver store.
- A command-line test tool (`AudioMixer.Cli`).

[0.1.0]: https://github.com/Marleybop/AudioMixer/releases/tag/v0.1.0
