# AudioMixer virtual audio driver

AudioMixer's own audio devices, so it can run with no SteelSeries software installed. It replaces the devices that
SteelSeries Sonar's driver provides today.

**Status: in development. Not signed. Only for a test machine with test signing on (never a gaming PC).**

## What it adds

| Device | Kind | Format | Used for |
|---|---|---|---|
| Game, Chat, Media, Aux | Playback | 48 kHz, 7.1 (default) or stereo, 16 or 32 bit | Apps play here; AudioMixer records each one by loopback and mixes it to your headset. |
| Mic Feed | Playback | 48 kHz stereo 32-bit | AudioMixer plays the processed mic here. |
| Microphone | Recording | 48 kHz stereo 32-bit | Carries what's played into Mic Feed. Discord and games record from it. |

Windows shows them as "Game (AudioMixer)", "Microphone (AudioMixer)" and so on.

How it works:

- The channel devices throw their audio away. Windows' loopback capture hands AudioMixer each channel before it reaches
  the driver, after Windows has applied that device's volume. The devices have no hardware volume or mute, so Windows
  applies those itself and the volume keys keep working.
- Mic Feed and Microphone are joined by a small buffer inside the driver (`Source/Main/cable.cpp`). It holds 10 to
  30 ms, sends silence when nothing is playing into Mic Feed, and keeps whole audio frames together so channels never
  swap.

- Copy-protected audio played into Mic Feed isn't passed on: the microphone gets silence for it, as Windows requires.

Known limits:

- An app that plays in exclusive mode bypasses Windows' mixer, so loopback captures nothing from it on that channel.
- Windows could pick Mic Feed as the default playback device, which would send all system sound to the microphone.
  AudioMixer needs to keep it from being the default.

## Build

Needs Visual Studio 2022 with the "Windows Driver Kit" component and WDK 10.0.26100. (Microsoft's current samples
target WDK 10.0.28000, which needs Visual Studio 2026.)

```
msbuild driver\AudioMixerVad.sln -p:Configuration=Debug -p:Platform=x64
```

The package (`AudioMixerVad.inf` and `.sys`) lands in `driver\x64\Debug\package`.

## Install on a test machine

1. Turn on test signing and reboot: `bcdedit /set testsigning on`.
2. Make the catalog and sign it with your test certificate: `Inf2Cat /driver:<package> /os:10_x64`, then
   `signtool sign /fd sha256 /sha1 <thumbprint> AudioMixerVad.cat`. Trust that certificate in the machine's Root and
   TrustedPublisher stores.
3. Install: `devcon install AudioMixerVad.inf ROOT\AudioMixerVad`.
4. Remove: `devcon remove ROOT\AudioMixerVad`, then `pnputil /delete-driver <oemNN.inf> /uninstall`.

## Signing for everyone else

Windows only loads kernel drivers Microsoft has signed. The plan is free attestation signing through
[OSSign](https://github.com/OSSign) once the project qualifies (about April 2027).

## Licence

This folder is based on Microsoft's
[SimpleAudioSample](https://github.com/microsoft/Windows-driver-samples/tree/main/audio/simpleaudiosample)
(Windows-driver-samples at commit `bc620750290b6bd463a8168ade5e54255ab9cac7`) and, like it, is licensed under the
Microsoft Public License: see [LICENSE](LICENSE). The rest of AudioMixer is MIT.
