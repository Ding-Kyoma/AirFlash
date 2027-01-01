# <img src="desktop/AirFlash.App/Assets/app.svg" width="36" height="36" alt="" style="vertical-align:middle" /> AirFlash

<p align="center">
  <a href="README.md">English</a> ·
  <a href="docs/README.zh-CN.md">简体中文</a> ·
  <a href="docs/README.es.md">Español</a>
</p>

<p align="center">
  <img src="docs/images/airflash-en.png" alt="AirFlash English interface" width="550" />
</p>

AirFlash supports existing two-device stereo pairs and low-latency playback from Windows.
Stream Windows desktop audio to HomePod through a native AirPlay 2 sender,
with support for HomePod OS 27.

AirFlash is an AirPlay 2 alternative to TuneBlade (AirPlay 1), designed to bring
Windows audio streaming to HomePods running newer versions of HomePod software.

## Installation

Download the latest release from [GitHub Releases](https://github.com/Ding-Kyoma/AirFlash/releases/latest), run
`AirFlash-X.Y.Z.msi`, and launch AirFlash from the installed shortcut. Apps and Features provides repair and uninstall.

The minimum target is **Windows x64, Windows 10 1809 / build 17763** (LTSC 2019),
including LTSC 2021, 22H2 and Windows 11. Windows 10 qualification is pending
affected-user testing. See [Windows compatibility and startup diagnostics](docs/WINDOWS-COMPATIBILITY.md)
for the candidate status and the PowerShell 5.1 diagnostic collector.

AirFlash is distributed as a Windows x64 executable and standalone MSI. Windows may show
a SmartScreen warning because release binaries are not code-signed. Use
**More info** and **Run anyway** only when the downloaded files are from a
source you trust.

For audio capture, we recommend **Settings > Audio capture > Specific audio endpoint**.
If you do not have an unused audio endpoint available, install a virtual endpoint
with [Virtual Audio Cable (VAC Lite)](https://software.muzychenko.net/freeware/vac471lite.zip)
or a similar tool, and route the audio you want to stream to that endpoint.

## Key features

- Streams Windows system audio to HomePod over AirPlay 2.
- Supports synchronized playback on existing two-device HomePod stereo pairs.
- Adds software groups: two-receiver stereo pairs and multi-room groups (3+ receivers) with
  synchronized playback, per-receiver synchronization offsets, independent hardware volume,
  per-receiver PCM/ALAC and UDP/TCP profiles, and 5 ms continuity transitions.
- Offers automatic device discovery, PIN pairing, and manual device setup.
- Lets you filter device discovery by selecting a network adapter in Settings.
- Includes selectable latency modes, tray operation, mute restoration,
  automatic reconnection, and connection diagnostics.
- Can follow the Windows volume, so volume keys and knobs set the HomePod volume.
- Provides a ten-band equalizer with presets and live preview in Settings.
- Captures a selected application or playback/recording endpoints, including virtual audio devices.
- Releases AirPlay sessions after configurable silence and reconnects when audio returns.
- Available as a portable Windows x64 app with English, Simplified Chinese, Traditional Chinese, German, Spanish, French, Italian, Brazilian Portuguese, Japanese, Korean, and Russian UI.

## Feature plan

See [audio continuity and schema v4](docs/audio-stereo-v3.md) for setup, protocol details,
simulation results and remaining hardware acceptance. Samsung, Mac and mixed-brand
playback and acoustic synchronization have not been qualified by this implementation.
See [audio quality: what the signal passes through](docs/AUDIO-QUALITY-CHAIN.md) for the
capture-to-HomePod chain, bit-exact passthrough and how to prove it with a PCM dump.

- [ ] Dolby Atmos support.

## Usage

1. Connect the PC and both HomePods to the same reachable local network.
2. Start AirFlash and wait for the receiver list to populate.
3. Select the complete `HomePod stereo · 2/2` entry and press play.
4. Complete PIN pairing in **Settings > Receivers** if the receiver requests it.
   If pairing fails with `pairing rejected (TLV error [2])`, open the Home app,
   set speaker access to **Everyone**, and try again.
5. Choose the capture endpoint and latency profile in Settings when the defaults
   are not suitable.

Stream formats are configured in **Settings > Receivers** for each receiver:
codec, sample rate, UDP/TCP transport, and clock strategy. Choices are filtered by
the receiver's `/info` capabilities without starting playback or pairing. Automatic
prefers a supported 44.1 kHz profile, then 48 kHz. Its label shows the expected
selection before playback and the negotiated selection while playing; unapplied
edits continue to show predictions. Offline or undetected receivers offer Automatic
and retain existing explicit settings as pending verification. Native stereo pairs
use their members' common capabilities. Software stereo and multi-room groups control all members'
common sample rate and default to 44.1 kHz. In **Settings > Receivers**, you can group
speakers into Stereo (L/R) pairs or Multi-Room groups with custom per-speaker offsets (±500 ms).

The control panel's **Global latency mode** changes the shared default. While the
current connecting, playing, or standby receiver uses an independent latency mode,
including either software stereo member, the control is disabled and points to
**Settings > Receivers**. Stopping playback restores it; the global default remains
editable in Settings.

New installations and reset settings default to **Normal · 200 ms**. The
selectable modes are Real-time, Normal, Buffered, and Custom. Existing settings
that used the retired adaptive mode load as Normal; other fixed modes and custom
values are preserved.

In **Settings > AirFlash streaming**, the 120/200/500 ms presets and 0–2000 ms
custom target also offer an independent **Force fixed latency** switch. With it
off, the existing recovery behavior remains. With it on, AirFlash does not
automatically increase latency or move the playback timeline: short stalls may
use brief silence and clear stale capture audio, while larger stalls reconnect
at the same target within the configured retry limit.

Receiver settings can inherit the global policy, keep recovery, or force a fixed
target. Forced software stereo requires every member to use the same forced
target; conflicts are reported before playback without changing the group or its
left/right synchronization offsets. Applying a target or policy change during
playback rebuilds the session.

A forced target below the receiver's reported minimum shows a warning and is
still attempted; the receiver may reject playback or remain silent. The control
panel distinguishes the requested target, engine plan, and receiver minimum.
These scheduling values are not measured end-to-end audio latency. Without
forcing, the existing negotiation of receiver latency remains in effect.
Latency mode and UDP/TCP transport are independent settings.

Stopping playback or cancelling a connection immediately shows **Disconnecting…**.
The playback button becomes available again after the old session is cleaned up.
AirFlash drains final engine output during shutdown and gives the engine a shared
two-second stop budget before terminating an unresponsive engine process.

**Settings > General > Reset and restart** asks once before clearing all settings
and receiver pairing. AirFlash stops playback and discovery, restores local mute,
disables startup at login, deletes `config.json` and `native-credentials`, and restarts
with defaults. Unsaved edits are discarded; logs and engine caches are retained.
Schema v4 removes the global sample rate: v1–v3 inherited rates become Automatic,
while explicit receiver and software group rates are preserved.

In **Settings > Audio capture**, **Specific audio endpoint** lists active playback
and recording devices with their type. For Voicemeeter, select the recording
endpoint corresponding to its B1/B2/B3 bus (for example, Voicemeeter Output)
and enable that bus for the desired audio in Voicemeeter. Playback devices use
loopback; recording devices capture their input directly. Automatic local mute
applies only to playback devices and never mutes a recording input.

**Specific application** captures the selected application and its child processes;
browsers include the complete process tree, not individual tabs. This native mode
requires Windows build 20348 or later. Older Windows versions retain endpoint
capture. The application selection is saved by executable path and follows a
restart when exactly one matching instance is running. If several independent
instances match, select an instance again. A missing application never falls back
to system audio.

To hear the target application only on HomePod while games and notifications stay
on your headphones, install a virtual cable such as [VB-CABLE](https://vb-audio.com/Cable/)
and use **Open Windows volume mixer** to route only that application's output to
**CABLE Input**. Select the application, or use **Specific audio endpoint → CABLE
Output · Recording**. Disable **Listen to this device** and any local monitoring.
Application capture never mutes your entire playback device. The manual Windows
routing remains after AirFlash stops; change it back when local playback is needed.
Virtual routing cannot guarantee capture of DRM-protected content, and capture,
resampling, and stream-format conversion do not guarantee bit-perfect output.

Enable **AirFlash streaming → Standby** to release the complete AirPlay session
after 5–300 seconds of silence (default duration: 10 seconds; disabled by default).
Capture continues locally, and detected audio automatically starts a new session.
Reconnection resumes current audio; its opening or short notification sounds may
be missed. HomePod manages its own power state after the session is released.

Receiver discovery runs while the control panel or **Settings > Receivers** is
visible, and remains active for software stereo topology changes during playback.
Otherwise it pauses when both are hidden. Previous results remain available;
pausing discovery does not interrupt playback. If automatic connection is enabled
globally or for a receiver, AirFlash also discovers devices for ten seconds at
startup. Open a receiver list to resume discovery afterwards.

AirFlash intentionally uses fresh application storage under `%APPDATA%/AirFlash`
and `%LOCALAPPDATA%/AirFlash`. It does not read configuration, credentials, or
engine caches created by the previous product name; users must configure and pair
again after installing AirFlash.

AirFlash checks for a stable release at startup by default; turn this off under **Settings > General**. Use **Settings > About > Check for updates** to check manually and open the download page. When a newer release is available, the control panel shows an **Update** entry next to the AirFlash title that opens the About page.

The real-time profile targets 120 ms; target and local transport timings are not measurements of end-to-end acoustic latency.

For `PTP exchange did not become ready`, see [PTP startup troubleshooting](docs/PTP-TROUBLESHOOTING.md)
for clock diagnostics and the correct engine process and UDP firewall rules.

See [Release workflow](docs/RELEASING.md) for version reservation and publishing.

See [Icon maintenance](docs/ICONS.md) for the vector source, generated resources, and high-DPI verification.

## Stack

- **C# / .NET 10 / WPF** for the Windows UI, tray integration, settings, and discovery
- **Rust** for WASAPI capture, AirPlay 2 sessions, HAP, PTP, RTP, and audio transport
- **Windows DNS-SD** for receiver discovery
- **WASAPI loopback** for system audio capture
- **PCM and ALAC** with encrypted RTP for HomePod playback
- **uv, pytest, and Ruff** for the finite validation tools and Python checks

The published application is self-contained and statically links the native MSVC runtime. It does not require Python, a separately installed .NET runtime, or a separately installed VC++ Redistributable.

## Development and build

Development requires Windows 10/11 x64, the .NET 10 SDK, the Rust MSVC toolchain,
and Visual Studio C++/Windows SDK components. Python 3.12+ and `uv` are used for
validation scripts only.

```powershell
uv sync --locked
pwsh scripts/build-native.ps1 -Check
pwsh scripts/dotnet.ps1 restore AirFlash.sln --locked-mode
pwsh scripts/dotnet.ps1 run --project AirFlash.App/AirFlash.App.csproj
pwsh scripts/build-dev.ps1
```

The development build produces:

- `dist/dev/AirFlash.exe`
- `dist/dev/AirFlash-X.Y.Z-dev.<commit>.msi`

The development package is labeled from the latest stable `vX.Y.Z` tag and the
current commit. It does not reserve a release version or push a tag. Uninstall an
existing same-version AirFlash package before installing a development MSI.

Use `pwsh scripts/build-release.ps1` only when performing a release; it requires a
clean release branch, reserves the next numeric version, and writes `dist/`.

Run the MSI directly. It installs the self-contained executable and provides optional desktop and Start menu shortcuts.
AirFlash uses the Windows DNS-SD API and does not require Bonjour or install a background service.
The Rust engine is embedded in the WPF executable and extracted to a content-addressed cache under `%LOCALAPPDATA%/AirFlash/engine/<hash>` at runtime.

## Tests

```powershell
pwsh scripts/dotnet.ps1 test AirFlash.sln
uv run pytest
uv run ruff check .
pwsh scripts/build-native.ps1 -Check
```

The ignored Rust soak test uses localhost UDP receivers only. Real HomePod tests
are intentionally limited to the repository's low-volume, five-second procedure.

See [Discovery stability](docs/DISCOVERY-STABILITY.md) for the isolated playback
retention regression check and repair validation notes.

## Local automation

The running desktop app accepts three local, same-Windows-user commands. The
control endpoint does not use TCP, launch new playback processes independently,
change receiver settings or expose pairing credentials. It is separate from the
single-instance window activation endpoint.

```powershell
$report = Join-Path $env:TEMP "airflash-control.json"
$p = Start-Process -FilePath ".\AirFlash.exe" -ArgumentList @("--control", "status", "--output", ('"' + $report + '"')) -Wait -PassThru
Get-Content -LiteralPath $report
$p.ExitCode
```

Replace `status` with `connect` or `disconnect`. The app must already be
running. Start it with the existing `--startup` flag if needed.

- `status`: read-only. Reports `state`, `receiver_id`, `active`, `stopping`,
  `audio_observed` and `audio_idle_ms` (monotonic elapsed time since the most
  recent detected audio, or null if unavailable). When a capture metric reports
  no audio yet, `audio_observed` is false; before metrics arrive it is null.
- `connect`: request the last receiver, if it is visible, online, complete and
  configured for auto-connect. It uses normal **automatic** admission (won't
  take over another device's playback or bypass local audio recovery). If any
  session is already active it does nothing. An `accepted` result means the
  connection request was admitted, not necessarily that playback is streaming.
  Inspect `status` for the outcome. A receiver requiring manual reconnect
  still requires the normal UI.
- `disconnect`: use normal playback cleanup and suppress immediate auto-connect;
  the app stays resident. A later explicit `connect` can request a new session.

Use a fresh report path or check the process exit code before reading an existing
file. Exit code 0 indicates success, 1 a rejected/unavailable operation, and 2
invalid CLI syntax or an output-file error. If a request times out its outcome
may be unknown; inspect status before retrying. No display-power-specific
policy is implemented by these commands.

## Contributing

Keep protocol behavior, pairing boundaries, and measurement limits explicit in
changes. Pull requests are welcome!

## License

[GPLv3+](LICENSE-GPLv3) or [Commercial License](LICENSE-COMMERCIAL.md).
