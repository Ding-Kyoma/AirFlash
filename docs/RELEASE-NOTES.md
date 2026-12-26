# AirFlash 0.7.3

Changes since AirFlash 0.7.2.

## Features

- Turn on **Control HomePod volume with the Windows volume** in Settings to adjust your HomePod, stereo pair, or group with your keyboard, volume knob, or Windows volume slider. Windows mute stays independent.
- Saved diagnostic reports now include recent changes in playback counters for the stream being reported. Group members use anonymous IDs.

## Bug Fixes

- Give overdue device lookups a turn and discard stale warnings after a network adapter change. The discovery check now uses the same results for its report and exit status.
- Reconnect to the selected receiver at its current address. Retry a group connection only when all members are available. Use the same address and port for capability checks and playback.
- Preserve spaces in receiver passwords and reject invalid or oversized input before it can be truncated or sent to the receiver.
- Read queued audio even if Windows misses a capture notification. Avoid reopening the capture device while it is still delivering silent audio.
- Honor **Restore** if an earlier attempt to keep the current mute state failed.
- Keep error details visible during retries. Dismissed notices stay closed until the message changes.
- Respect **Stop** when an earlier auto-connect settings change finishes saving. Keep **Stop** available if the playback engine fails to close.
- Prevent new playback, pairing, and retry attempts during shutdown, and finish cleanup even if an earlier step fails.

Download **AirFlash-0.7.3.msi** or the portable **AirFlash.exe**. Verify the download against **SHA256SUMS.txt**. The binaries are unsigned.
