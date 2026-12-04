# AirFlash 0.7.2

Changes since AirFlash 0.7.1.

## Features

- Include recent changes to capture and transport counters when you copy diagnostics from Monitor, including history for receivers that recently left a group.
- Report capture padding alongside the other capture counters and include dropped receiver commands in transport metrics.

## Bug Fixes

- Limit how long device discovery waits for DNS results and safely finish outstanding requests when discovery stops.
- Send playback to the receiver you selected, even when other entries share its address. Automatic connection can try another eligible receiver after a failed attempt and respects newer playback requests.
- Require two distinct hosts for a native stereo pair and improve PTP timing negotiation with compatible receivers.
- Dismiss a pairing prompt when the receiver or engine stops waiting for input. Keep receiver controls and Settings choices clear of scrollbars.
- Offer to restore the previous mute state of a Windows playback device if AirFlash is interrupted while muting local playback. Refresh the capture format when an audio endpoint reopens.
- Stop sending group traffic after a receiver ends the session. Finish pending metadata requests before disconnecting and clear Now Playing information when its Windows media source closes.
- Keep copied engine diagnostics associated with the stream that requested them and show engine errors when startup or application queries fail.

Download **AirFlash-0.7.2.msi** or the portable **AirFlash.exe**. Verify the download against **SHA256SUMS.txt**. The binaries are unsigned.
