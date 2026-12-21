# Changelog

All notable changes to this project are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Added
- AirPlay 1 support for speakers that don't do AirPlay 2, chosen automatically (tried on a Triangle AIO Twin).
- `tools/install.ps1`: builds and installs the app for the current user and starts it at sign-in.
- Runs on a newer .NET when .NET 8 isn't installed.
- Chromecast and Google Cast support: Cast devices (Chromecast, Google/Nest speakers, Cast-enabled TVs and soundbars) appear in their own Google Cast section of the Speakers menu (AirPlay speakers have their own section too) and play a live WAV stream served by the app. Speakers fetch the audio on a fixed TCP port, 50080 by default (`CastStreamPort` in settings.json), so a firewall can allow just that. If a speaker can't reach the PC (e.g. a router blocking its network), the app stops and says so instead of retrying.
- PTP timing for non-Apple AirPlay 2 speakers that need it, such as Samsung soundbars (tried on an HW-Q990D). Apple speakers keep NTP timing.
- `--volume` option for the headless `--cli` mode.
- The log now shows each speaker's mDNS record, the pairing replies, the speaker's event-channel messages and, for PTP speakers, its clock announcements.

### Fixed
- Reconnecting follows a speaker that has changed address or port (e.g. after it restarts) instead of retrying the old one forever.
- The Speakers menu no longer fills up with duplicates: a speaker keeps one entry when its address, port or name changes, and is removed when it says goodbye or has not answered for about 10 minutes.
- AirPlay speaker names show spaces instead of DNS escapes (`TRIANGLE AIO TWIN_D291`, not `TRIANGLE\032AIO\032TWIN_D291`); the saved last speaker still matches.
- Speakers whose address arrives in a separate mDNS message from their service record (common when a router relays mDNS between subnets) are now found reliably.
- A failed pairing now says what the speaker answered instead of "The given key '2' was not present in the dictionary".

## [1.0.0]

First release.

### Added
- Windows tray app that streams system audio to a HomePod over AirPlay 2 (tested on one HomePod mini from Windows 10; other AirPlay 2 speakers untested).
- Adjustable latency from 0.00 to 4.00 s: presets, a custom value, or Auto (measures your Wi-Fi at connect).
- Separate capture and send threads, precise packet pacing and per-packet clock-drift correction.
- Saved speaker volume (default 33 %), never forced to 100 %.
- Automatic reconnect with backoff; follows the Windows default output device.
- Optional "mute this PC's speakers while streaming".
- Headless `--cli` test mode and `tools/analyze_sent.py` click analysis.

### Known limitations
- Windows only; audio is sent as uncompressed PCM (no ALAC).
- Unsigned binaries (SmartScreen warning).

[1.0.0]: https://github.com/priteshkedar789/airplay-fox/releases/tag/v1.0.0
