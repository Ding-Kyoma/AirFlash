# AirFlash 0.7.1

Changes since AirFlash 0.7.0.

## Features

- Enable bit-exact passthrough by default when the Windows capture and stream sample rates match. During steady playback at unity gain, AirFlash preserves 16-bit PCM samples without resampling or dithering, with small corrections for clock drift.
- Add native AirPlay stereo pairs to multi-room groups as a single playback destination.
- Let the experimental Sound Glow setting follow the current album cover from a compatible Windows media player.

## Bug Fixes

- Apply a native stereo pair's configured latency when it plays in a multi-room group.
- Recover valid settings and speaker groups when a saved speaker group is malformed.
- Report errors reading a saved receiver password so credential storage problems can be diagnosed.
- Honor PATH order when selecting the .NET executable for command-line builds.

Download **AirFlash-0.7.1.msi** or the portable **AirFlash.exe**. Verify the download against **SHA256SUMS.txt**. The binaries are unsigned.
