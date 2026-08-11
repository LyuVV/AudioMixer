# Audio Device Mixer

A Windows desktop app (WPF, .NET) for **mixing audio from multiple sound devices into one output device** in real time.

Example use case: audio from a monitor's speakers and desktop speakers is mixed and played through headphones.

## Features

- Capture audio from any playback device via **WASAPI loopback** (monitors, speakers — whatever they are playing)
- Capture microphones and line-in devices as well
- Mix any combination of inputs into a single output device
- Per-input and master volume controls
- Live peak-level meters for every input and the master bus
- Choppy-output diagnostics: output underrun counter and per-input gap counters
- Automatic resampling of every input to the output device's format (Media Foundation)
- Dark theme, persistence of all settings (`%APPDATA%\AudioMixer\settings.json`): output device, volumes, enabled inputs, window geometry

## Requirements

- Windows 10/11 (x64)
- .NET 10 SDK to build, or just run the published exe

## Build & run

```sh
cd src/AudioMixer
dotnet build -c Release
dotnet run
```

The executable is produced at `src\AudioMixer\bin\Release\net10.0-windows\AudioMixer.exe`.

## Repository layout

```
├── README.md
├── .gitignore
└── src/
    └── AudioMixer/   # WPF application (all code)
```

## How to use

1. Pick the output device in the top dropdown ("Output (play to)").
2. Check the input devices you want to mix. Devices listed as `(speaker / loopback)` capture whatever that device is currently playing; devices listed as `(microphone / input)` capture microphones and line inputs.
3. Adjust per-input volumes (and the master volume).
4. Press **Start** — the button switches to **Stop** while mixing.
5. The "Output underruns / Input gaps" counter in the bottom-right corner shows transport health: a slowly growing underrun count or per-input gap counts indicates a source or device that cannot keep up.

## How it works

- `InputChannel` — WASAPI loopback/capture per device, buffered and resampled (Media Foundation) to the output mix format
- `MixingEngine` — a real-time mixing thread sums all input streams with per-channel gain (2x realtime production rate, adaptive pacing), then renders the mix to the output device via WASAPI shared mode (`WasapiOut`)
- `MixFormatInfo` — inspects the output device's mix format and builds the conversion chain around it
- Built on [NAudio](https://github.com/naudio/NAudio)

## Notes & limitations

- Real-time mixing latency is roughly 100–250 ms.
- Do not select the same device as both an input and the output — this creates a feedback loop (the app warns about it).
- If you can hear the source devices directly while mixing, the direct sound and its delayed copy will overlap (comb/flanger effect). Mute the source speakers if you want to hear only the mix.
- Windows audio enhancements on capture devices can add jitter; disable them in *Sound settings → Device properties → Enhancements* if gaps appear.
