# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.4.0] - 2026-12-19

### Added

- Update checks using the AppUp package against GitHub Releases of `LyuVV/AudioMixer`.
- New **Settings** tab with an **Updates** section: check mode (manually, on startup, at an interval), configurable interval in minutes, download folder with a folder picker, desktop notification toggle, **Check now** and **Download and install** buttons.
- Downloaded update packages are saved in the chosen download folder (default `%LOCALAPPDATA%\AudioMixer\updates`); **Download and install** shows download progress, extracts the release, closes the app, applies the update and restarts the app (the previous version restarts if applying fails, with the error reported at next launch).
- New versions are reported in the status bar and, when enabled, shown as a Windows desktop notification (balloon notification via the notification area icon).

## [1.3.0] - 2026-12-05

### Added

- Drag-and-drop reordering of devices in the Mixer and Devices lists; the order is saved and restored.
- Device endpoint GUID is shown on the Devices tab with a copy button.
- Settings are restored by matching the full device name when a device GUID changes after a reboot.

### Changed

- `settings.json` now lives next to the executable instead of `%APPDATA%\AudioMixer`; existing settings are migrated on first launch.
- Checkboxes are available again on the Mixer tab as well as on the Devices tab.
- A new device label defaults to the device name.
- Removed "(speaker / loopback)" and "(microphone / input)" suffixes from device names and section headers.

## [1.2.0] - 2026-12-05

### Added

- New **Devices** tab for editing devices: checkboxes select which devices are used as inputs and a text
  field sets a custom label per device.
- Custom labels are shown in the mixer list, the **Output (play to)** dropdown and the per-app output
  dropdown, and are persisted in `settings.json`.
- Checked playback devices are removed from **Output (play to)**; unchecking a device adds it back,
  which prevents selecting the same device as both input and output.

### Changed

- On first launch all devices are unchecked; subsequent launches restore the previous selection.

## [1.1.0]

### Added

- Per-application volume, mute and output-device routing.
