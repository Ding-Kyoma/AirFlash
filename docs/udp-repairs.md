# Recovery during short network stalls

The real-time UDP sender now services receiver requests during the existing
sleep loop between audio frames. At 44.1 kHz, a 352-sample frame lasts about
8 ms. The loop already wakes at most 2 ms apart when scheduling permits.
Group members share up to 1 ms of repair work per idle pass, with 0.5 ms
reserved before the next frame. The normal send path still sends fresh audio
to every member before servicing requests.

The sender intersects each request with cached audio, skips expired or absent
packets, and merges overlapping requests for the same outstanding packet and
return address. It orders work by original send time across sequence wrap.
A new request after a reply still gets served. Each pass reads at most 16
requests and sends at most 32 packets, including any backups.

A second copy can cover a lost reply without waiting for another round trip.
Copies reuse the original encrypted RTP bytes. They run behind requested repairs,
at most two per pass, with at most six reservations per receiver in 250 ms.
The delay is half the remaining time above a 40 ms guard, capped at 10 ms.
Delays under 2 ms are skipped. A new request cancels a pending copy. Before
sending, the engine checks the current playout deadline again. The trade-off
is extra UDP traffic when requests arrive. Clean links without requests
send no copies. TCP buffering, volume and playback latency settings are unchanged.

## Reproduce the comparison

Run this command from the repository root on Windows. For an upstream comparison,
copy only `native/airflash-engine/tests/repair_replay.rs` into the same path in
a checkout of Ding-Kyoma/AirFlash at `e1b2354` and run the same command.

```powershell
cargo test --locked --release --manifest-path native/airflash-engine/Cargo.toml --test repair_replay -- --ignored --nocapture
```

The localhost peer requests four ALAC packets across sequence wrap in each of
20 trials per case. The history uses synthetic packet ages and a 300 ms latency.
Both builds get four service calls spaced by 8 ms sleeps, so the additional
between-frame polling is excluded from this comparison. The peer verifies
each response against the original encrypted packet and counts each sequence
once. In the lost-reply case it discards the first response for one rotating
sequence per trial. The stale case puts 40 expired entries before four live
ones with approximately 8, 16, 24 and 32 ms left when the history is created.

| Unique packets received after four passes | Upstream | Fork |
| --- | ---: | ---: |
| Four playable packets | 80/80 | 80/80 |
| Forty expired entries first | 60/80 | 80/80 |
| One initial reply discarded per trial | 60/80 | 80/80 |

These are one Windows run's local delivery counts. Wall-clock scheduling can
change the results. The test models receiver requests, not the entire AirPlay
session. It cannot predict audible dropout rates on Wi-Fi. If requests arrive
after playout, no resend can help. Increasing the configured buffer may then
help at the cost of higher latency.
