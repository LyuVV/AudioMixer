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
- Custom labels for devices (default: device name), shown in the mixer, output dropdown and per-app routing list
- Checkboxes on both the Mixer and Devices tabs; devices used as inputs are automatically hidden from "Output (play to)" to prevent feedback loops
- Drag-and-drop device reordering in the Mixer and Devices lists; the device GUID is shown on the Devices tab with a copy button
- Dark theme, persistence of all settings (`settings.json` next to the executable): output device, volumes, input selection, labels, device order, window geometry
- Settings are matched by device name if the device GUID changes after a reboot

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

1. Open the **Devices** tab to set custom labels (pre-filled with the device name), check the devices you want to use as inputs, see their GUIDs and drag the ⠿ handle to reorder them. Checked playback devices disappear from "Output (play to)"; unchecking them adds them back. On first launch nothing is checked; later launches restore your selection and order.
2. On the **Mixer** tab, check inputs (same flag as on the Devices tab), drag the ⠿ handle to reorder and pick the output device in the top dropdown ("Output (play to)"). Playback devices capture whatever they are currently playing; microphones and line inputs are captured directly.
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
- A device checked as an input cannot be picked as the output — it is hidden from "Output (play to)" to avoid a feedback loop.
- If you can hear the source devices directly while mixing, the direct sound and its delayed copy will overlap (comb/flanger effect). Mute the source speakers if you want to hear only the mix.
- Windows audio enhancements on capture devices can add jitter; disable them in *Sound settings → Device properties → Enhancements* if gaps appear.

## License

Released under the [MIT License](LICENSE).

The application icon (`src/AudioMixer/icon-headphones.ico`) is original artwork created for this project.
The app depends on [NAudio](https://github.com/naudio/NAudio), which is also licensed under the MIT License.
