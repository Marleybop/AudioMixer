# Third-party notices

AudioMixer itself is under the [MIT license](LICENSE). The release build includes these libraries, unchanged, under their own licenses.

| Library | License | Source |
|---|---|---|
| .NET runtime and WPF | MIT | https://github.com/dotnet/runtime, https://github.com/dotnet/wpf |
| CommunityToolkit.Mvvm | MIT | https://github.com/CommunityToolkit/dotnet |
| H.NotifyIcon, H.NotifyIcon.Wpf, H.GeneratedIcons.System.Drawing | MIT | https://github.com/HavenDV/H.NotifyIcon |
| NAudio.Core, NAudio.Wasapi | MIT | https://github.com/naudio/NAudio |
| HidSharp | Apache-2.0 | https://software.seekye.com/hidsharp |
| System.IO.Ports, System.Management, System.Numerics.Tensors | MIT | https://github.com/dotnet/runtime |
| Mono.Posix.NETStandard | MIT | https://github.com/mono/mono |
| LibreHardwareMonitorLib | MPL-2.0 | https://github.com/LibreHardwareMonitor/LibreHardwareMonitor |
| DiskInfoToolkit, RAMSPDToolkit-NDD, BlackSharp.Core (used by LibreHardwareMonitorLib) | MPL-2.0 | https://github.com/Blacktempel |
| DeepFilterNet 3 library and model (noise cancelling, built from source at v0.5.6) | MIT or Apache-2.0 | https://github.com/Rikorose/DeepFilterNet |
| tract (ONNX inference, used by DeepFilterNet) | MIT or Apache-2.0 | https://github.com/sonos/tract |
| Other Rust crates linked into audiomixer_denoise.dll (about 100, listed in native/denoise/Cargo.lock) | Permissive: mostly MIT or Apache-2.0; also Apache-2.0 only (prost), Zlib (zlib-rs), CC0-1.0 (tiny-keccak), Unlicense or MIT, BSD | https://crates.io |
| Steam Audio 4.8.1 (spatial audio, Valve's signed release, only its Windows DLL) | Apache-2.0; it includes Intel IPP (Intel Simplified Software License), FFTS, PFFFT and MySOFA (BSD-style) and Embree (Apache-2.0), listed in SteamAudio-THIRDPARTY.md next to the DLL | https://github.com/ValveSoftware/steam-audio |

The MPL-2.0 libraries are used as published on NuGet. Their source code is at the links above.

**AudioMixer's driver** (`driver/`, in development and not part of releases yet) is based on Microsoft's
[SimpleAudioSample](https://github.com/microsoft/Windows-driver-samples/tree/main/audio/simpleaudiosample) and is licensed under
the Microsoft Public License (MS-PL), in `driver/LICENSE`.

**Not included:**
- **The PawnIO driver** (GPL), which the optional CPU temperature needs. Install it yourself from https://pawnio.eu/.
- **SteelSeries software.** AudioMixer uses the Sonar driver and engine that SteelSeries GG has already installed on your PC.

**Weather data** is from [Open-Meteo.com](https://open-meteo.com/), under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).
