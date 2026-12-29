//! Same simulated NACK arrivals and service opportunities on both versions.
//! No live receiver or capture endpoint is used.
use airflash_engine::{
    rtp::{PCM_BYTES, Packetizer},
    transport::MediaTransport,
};
use std::{
    net::UdpSocket,
    thread,
    time::{Duration, Instant},
};

fn local() -> UdpSocket {
    UdpSocket::bind("127.0.0.1:0").unwrap()
}

// Four missing ALAC packets straddle sequence wrap. Optionally put stale
// requests ahead of them or discard one reply at the simulated receiver.
fn trial(stale: u16, age_ms: u64, discard: Option<usize>) -> (usize, usize) {
    let peer = local();
    peer.set_nonblocking(true).unwrap();
    let mut p = Packetizer::new([3; 32], 65534 - stale, 0, 1);
    p.enable_alac();
    let latency = Duration::from_millis(300);
    p.configure_latency(latency);
    let mut originals = vec![];
    let base = Instant::now();
    for i in 0..stale + 4 {
        let age = age_ms + 8 * u64::from(stale + 3 - i);
        let sent = base - Duration::from_millis(age);
        let bytes = p
            .packet_at(&[i as u8; PCM_BYTES], false, sent, sent + latency)
            .unwrap();
        if i >= stale {
            originals.push(bytes);
        }
    }
    let control = local();
    let address = control.local_addr().unwrap();
    let mut media = MediaTransport::new(p, local(), control, peer.local_addr().unwrap()).unwrap();
    let [hi, lo] = (65534 - stale).to_be_bytes();
    peer.send_to(&[0x80, 0xd5, 0, 1, hi, lo, 0, (stale + 4) as u8], address)
        .unwrap();
    let mut received = [0u32; 4];
    let mut first = 0;
    for pass in 0..4 {
        if pass > 0 {
            thread::sleep(Duration::from_millis(8));
        }
        media.service_retransmits();
        let mut buf = [0; 2048];
        loop {
            match peer.recv(&mut buf) {
                Ok(n) => {
                    assert_eq!(&buf[..2], &[0x80, 0xd6]);
                    let i = u16::from_be_bytes([buf[2], buf[3]]).wrapping_sub(65534) as usize;
                    assert_eq!(&buf[4..n], originals[i]);
                    received[i] += 1;
                }
                Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => break,
                Err(e) => panic!("{e}"),
            }
        }
        if pass == 0 {
            first = received.iter().filter(|&&n| n > 0).count();
        }
    }
    let recovered = received
        .iter()
        .enumerate()
        .filter(|&(i, &n)| n > u32::from(discard == Some(i)))
        .count();
    (first, recovered)
}

#[test]
#[ignore = "wall-clock loopback comparison; run explicitly with --ignored --nocapture"]
fn compare_repair_windows() {
    for (label, stale, age, drop_one) in [
        ("clean", 0, 80, false),
        ("stale_prefix", 40, 268, false),
        ("first_reply_lost", 0, 160, true),
    ] {
        let mut first = 0;
        let mut total = 0;
        for i in 0..20 {
            let (a, b) = trial(stale, age, drop_one.then_some(i % 4));
            first += a;
            total += b;
        }
        println!(
            "{label}: first pass before loss {first}/80, unique received after loss over four passes {total}/80"
        );
    }
}
