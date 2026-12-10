# AudioMixer

My lightweight replacement for the SteelSeries GG / Sonar apps, for the **Arctis Nova Pro Wireless** on Windows.

GG and Sonar use over a gigabyte of RAM between them and kept falling over on me, so I replaced the apps. AudioMixer keeps the parts that already work well: the Sonar virtual audio driver and the Sonar audio engine that GG installs.

> Work in progress. Routing, ChatMix, the mic, EQ and effects, and the headset settings all work on my setup. Per-app routing (an Apps page) is next.

## What it does

- **Channels:** Game, Chat, Media, Aux and Mic, using Sonar's virtual devices. Apps play to a channel, and every channel goes to your real output.
- **EQ and effects per channel**, the same as Sonar's: a 10-band parametric EQ you drag on a graph, bass/voice/treble boosts,
  spatial audio, volume boost and smart volume on Game, Media and Aux; ClearCast AI noise cancelling, echo cancelling, noise reduction,
  noise gate and compressor on Chat and Mic. Sonar's preset library (and anything you saved in Sonar) shows up, and you can save your own.
- **Each channel can play on its own device**, or follow your priority list.
- **Add or remove channels:** Media and Aux can be added to or removed from the mixer, which also turns them on or off in Windows. Sonar's driver has four playback channels plus the mic, so that's the limit.
- **ChatMix:** the dial on the base station balances Game against Chat, the same as in Sonar. The switch in the app turns ChatMix on or off on the base station.
- **Device priority:** the headset is used while it's switched on. When you turn it off, audio moves to the next device in your list in about 150 ms.
- **Blocklist:** keeps devices like a controller's speaker and mic disabled, so they can't take over as the default.
- **Mic:** your headset mic goes to the virtual "Sonar - Microphone" that Discord and games record from, with its own volume and mute.
- **Base station screen:** pick what it shows, with a live preview in the app:
  - its normal display, or off;
  - AudioMixer's widget (headset and spare battery, a big mic live/muted, volume);
  - **PC stats:** CPU and GPU load and temperature, RAM and VRAM;
  - **weather** for your town, now and today, with falling snow and rain, fog, lightning or stars to match;
  - a **clock** with the date (12- or 24-hour, seconds if you like);
  - the clock, widget, stats and weather taking turns;
  - your own pictures and animated GIFs (drop them in `%APPDATA%\AudioMixer\Screens`).

  The screen can also turn itself off after a while with no keyboard, mouse or dial use, handy if the PC stays on overnight.
- **Headset settings:** base station EQ, sidetone, mic volume, line out and stream mix, screen and mute light brightness, Bluetooth, sleep timer, battery, firmware and status, all talking straight to the base station.
- **AudioMixer's own audio engine** (preview, off by default; Settings → Audio engine): plays Game, Chat, Media, Aux and the mic
  itself instead of Sonar's APO. It takes about 45 ms from a channel to the headset, where Sonar takes about 85 ms on Game and
  125 ms on Chat. It has its own EQ (matched to Sonar's, boosts included), smart volume and spatial audio (Steam Audio). The mic
  and Chat get AI noise cancelling (DeepFilterNet 3), a noise gate, a compressor and Windows' echo cancelling. Not yet: impact
  (keystroke) reduction, and spatial audio's speakers mode and distance. If AudioMixer closes or crashes, the channels go back
  to Sonar. It's the first step towards running with no SteelSeries software at all.
- Runs from the tray, no admin rights needed.

## Requirements

- Windows 10/11 x64, .NET 10.
- SteelSeries GG **installed**. AudioMixer uses its signed Sonar driver and audio engine, so GG has to stay installed, but none of its apps need to run. AudioMixer can stop GG and turn off its autostart, and you can undo that in Settings. (I'm testing whether the driver can be kept after uninstalling GG; until then, keep GG installed.)
- An Arctis Nova Pro Wireless (base station USB `1038:12E0`). Routing and channels also work without the headset settings.

## CPU temperature

GPU temperature and load, CPU load and memory come from Windows itself and need nothing extra. The CPU temperature needs a kernel driver, so it's optional:

1. Install the free [PawnIO](https://pawnio.eu/) driver. I don't bundle it.
2. Turn on **Show the CPU temperature** on the Headset page and click Yes on the one admin prompt.

That copies AudioMixer to `C:\Program Files\AudioMixer\Sensors` and adds a scheduled task, "AudioMixer Sensors", that runs that copy as administrator with `--sensors`. It reads the temperature with LibreHardwareMonitorLib and passes it to AudioMixer over a local pipe. AudioMixer starts it when it needs it, without another prompt, and it quits by itself 30 seconds after AudioMixer stops listening. The task runs the copy in Program Files, not the app in your own folders, because anything running as you can change files there, and the task would run them as administrator. After an update, turning the switch off and on again refreshes the copy. To remove it all, run `AudioMixer.exe --remove-sensors` (it asks for admin).

## Build

```
dotnet build src/AudioMixer.slnx -c Release
```

Noise cancelling and spatial audio need native files, which the build leaves out until you make them. Without them the app
runs and shows those effects as unavailable.

```
pwsh tools/build-native.ps1
```

That needs [Rust](https://rustup.rs/) and the Visual Studio C++ build tools. It builds `native/denoise`, my small wrapper around
[DeepFilterNet](https://github.com/Rikorose/DeepFilterNet) checked out at a pinned release. It also fetches Valve's
[Steam Audio](https://github.com/ValveSoftware/steam-audio) release and checks it against a pinned SHA-256 and Valve's
signature. Everything goes to `native/bin` (about 80 MB), and builds copy it next to the app.

- `src/AudioMixer.Core`: headset protocol, Sonar engine control, AudioMixer's own engine (`Engine/`), routing, mic bridge, config.
- `src/AudioMixer.App`: WPF tray app (`AudioMixer.exe`).
- `src/AudioMixer.Tests`: unit tests (`dotnet test --project src/AudioMixer.Tests`). The noise cancelling and spatial audio tests
  skip when the native files aren't built.
- `src/AudioMixer.Cli`: test host (`list`, `status`, `run`, `watch`, `apo`, `sound`, `presets`, `stats`, `weather <town>`, `cpu-temp`,
  `driver-status`, `driver-restore`, and for the engine `engine`, `latency`, `eq-compare`, `mic-check`, `volume-check`, `denoise`,
  `meter`, …).
- `notes/FINDINGS.md`: my notes on the base station protocol and the Sonar engine, with how sure I am of each.
- `driver/`: AudioMixer's own virtual audio driver, in development (MS-PL, see `driver/README.md`).
- `tools/make_icon.py`: draws the app icon (needs Pillow).

## Logs

AudioMixer writes a log to `%LOCALAPPDATA%\AudioMixer\logs\audiomixer.log` (one older copy is kept as `audiomixer.1.log`). The
administrator-run CPU temperature reader writes no log.

## Safety

The app only sends the base station the setting commands on an allowlist (`NovaProProtocol.AllowedCommands`). Firmware update, bootloader and reset commands are refused in code. Use GG for firmware updates.

## Disclaimer

This is an independent project. It isn't affiliated with, endorsed by, or supported by SteelSeries. SteelSeries, Arctis, GG and Sonar are trademarks of their owners. The repository contains no SteelSeries code or files. It uses SteelSeries software that is already installed on your PC.

## License

[MIT](LICENSE)

AudioMixer uses [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0) for the CPU temperature, unchanged from NuGet. Weather data is by [Open-Meteo.com](https://open-meteo.com/) under CC BY 4.0. Their free API is for non-commercial use, and AudioMixer asks it once every 15 minutes.
