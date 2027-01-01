//! Monotonic media clock and a bounded unicast PTPv2 probe master.
//! Implements the AirPlay PTP wire profile; no system clock is changed.
use crate::rtsp::Cancellation;
use anyhow::{Context, Result};
use std::{
    net::{IpAddr, Ipv4Addr, UdpSocket},
    sync::{
        Arc,
        atomic::{AtomicU64, Ordering},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};
#[derive(Clone)]
pub struct Clock {
    origin: Instant,
    epoch_ns: u64,
}
impl Default for Clock {
    fn default() -> Self {
        Self::new()
    }
}
impl Clock {
    pub fn new() -> Self {
        Self {
            origin: Instant::now(),
            epoch_ns: SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap_or(Duration::ZERO)
                .as_nanos() as u64,
        }
    }
    pub fn now_ns(&self) -> u64 {
        self.epoch_ns + self.origin.elapsed().as_nanos() as u64
    }
}
fn header(kind: u8, len: usize, clock: u64, seq: u16, flags: u16, interval: i8) -> Vec<u8> {
    let mut p = vec![0; len];
    p[0] = 0x10 | kind;
    p[1] = 2;
    p[2..4].copy_from_slice(&(len as u16).to_be_bytes());
    p[6..8].copy_from_slice(&flags.to_be_bytes());
    p[20..28].copy_from_slice(&clock.to_be_bytes());
    p[28..30].copy_from_slice(&0x8005u16.to_be_bytes());
    p[30..32].copy_from_slice(&seq.to_be_bytes());
    p[33] = interval as u8;
    p
}
fn timestamp(out: &mut [u8], ns: u64) {
    out[..6].copy_from_slice(&(ns / 1_000_000_000).to_be_bytes()[2..]);
    out[6..10].copy_from_slice(&((ns % 1_000_000_000) as u32).to_be_bytes());
}
fn tlv(data: &[u8]) -> Vec<u8> {
    let mut out = vec![0, 3];
    out.extend((data.len() as u16).to_be_bytes());
    out.extend(data);
    out
}
pub fn announce(clock: u64, seq: u16, ns: u64) -> Vec<u8> {
    let mut p = header(11, 76, clock, seq, 0x0408, 0);
    timestamp(&mut p[34..44], ns);
    // Local oscillator; priority is a preference, not a claim of GPS accuracy.
    // Clock class 248 stays default/local; advertise a realistic free-running
    // software-master accuracy and standard scaled log variance.
    p[47] = 96;
    p[48] = 248;
    p[49] = 0x23;
    p[50..52].copy_from_slice(&0x436Au16.to_be_bytes());
    p[52] = 128;
    p[53..61].copy_from_slice(&clock.to_be_bytes());
    p[63] = 0xa0;
    p[64..68].copy_from_slice(&[0, 8, 0, 8]);
    p[68..].copy_from_slice(&clock.to_be_bytes());
    p
}
pub fn sync_pair(clock: u64, seq: u16, ns: u64) -> (Vec<u8>, Vec<u8>) {
    let mut sync = header(0, 44, clock, seq, 0x0608, -3);
    timestamp(&mut sync[34..], ns);
    let mut follow = header(8, 96, clock, seq, 0x0408, -3);
    timestamp(&mut follow[34..44], ns);
    let mut rate = vec![0; 28];
    rate[..6].copy_from_slice(&[0, 0x80, 0xc2, 0, 0, 1]);
    let mut cid = vec![0; 16];
    cid[..6].copy_from_slice(&[0, 0x0d, 0x93, 0, 0, 4]);
    cid[6..14].copy_from_slice(&clock.to_be_bytes());
    follow[44..76].copy_from_slice(&tlv(&rate));
    follow[76..].copy_from_slice(&tlv(&cid));
    (sync, follow)
}
fn delay_resp(clock_id: u64, req: &[u8], t_recv: u64) -> Vec<u8> {
    let seq = u16::from_be_bytes([req[30], req[31]]);
    let mut response = header(9, 54, clock_id, seq, 0x0408, -3);
    timestamp(&mut response[34..44], t_recv);
    response[44..54].copy_from_slice(&req[20..30]);
    response
}
fn pdelay_resp(clock_id: u64, req: &[u8], t_recv: u64) -> Vec<u8> {
    let seq = u16::from_be_bytes([req[30], req[31]]);
    let mut response = header(3, 54, clock_id, seq, 0x0408, -3);
    timestamp(&mut response[34..44], t_recv);
    response[44..54].copy_from_slice(&req[20..30]);
    response
}
fn pdelay_follow_up(clock_id: u64, req: &[u8], t3: u64) -> Vec<u8> {
    let seq = u16::from_be_bytes([req[30], req[31]]);
    let mut follow = header(10, 54, clock_id, seq, 0x0408, -3);
    timestamp(&mut follow[34..44], t3);
    follow[44..54].copy_from_slice(&req[20..30]);
    follow
}

#[cfg(windows)]
fn set_multicast_interface(socket: &UdpSocket, ip: Ipv4Addr) {
    use std::os::windows::io::AsRawSocket;
    #[link(name = "ws2_32")]
    unsafe extern "system" {
        fn setsockopt(s: usize, level: i32, optname: i32, optval: *const i8, optlen: i32) -> i32;
    }
    const IPPROTO_IP: i32 = 0;
    const IP_MULTICAST_IF: i32 = 9;
    let octets = ip.octets();
    unsafe {
        let _ = setsockopt(
            socket.as_raw_socket() as usize,
            IPPROTO_IP,
            IP_MULTICAST_IF,
            octets.as_ptr().cast::<i8>(),
            octets.len() as i32,
        );
    }
}

#[cfg(not(windows))]
fn set_multicast_interface(_socket: &UdpSocket, _ip: Ipv4Addr) {}

pub struct PtpMaster {
    pub clock_id: u64,
    pub received: Arc<AtomicU64>,
    cancel: Cancellation,
    worker: Option<JoinHandle<()>>,
}
impl PtpMaster {
    pub fn start(peers: Vec<IpAddr>, clock: Clock) -> Result<Self> {
        Self::start_with_local_ip(peers, clock, None)
    }

    pub fn start_with_local_ip(
        peers: Vec<IpAddr>,
        clock: Clock,
        local_ip: Option<Ipv4Addr>,
    ) -> Result<Self> {
        // Keep wildcard receive binding so delay requests to multicast or alternate
        // local interface addresses still arrive. When local_ip is given, steer
        // outbound multicast via IP_MULTICAST_IF without narrowing unicast receive.
        let event = UdpSocket::bind("0.0.0.0:319").context("PTP port 319 unavailable")?;
        let general = UdpSocket::bind("0.0.0.0:320").context("PTP port 320 unavailable")?;
        crate::transport::disable_udp_connreset(&event);
        crate::transport::disable_udp_connreset(&general);
        if let Some(ip) = local_ip {
            set_multicast_interface(&event, ip);
            set_multicast_interface(&general, ip);
        }
        event.set_nonblocking(true)?;
        general.set_nonblocking(true)?;
        let mut qos_flows = Vec::with_capacity(peers.len() * 2);
        for peer in &peers {
            if let Some(flow) = crate::net_qos::attach_udp_peer(
                &event,
                (*peer, 319).into(),
                crate::net_qos::TrafficClass::Voice,
            ) {
                qos_flows.push(flow);
            }
            if let Some(flow) = crate::net_qos::attach_udp_peer(
                &general,
                (*peer, 320).into(),
                crate::net_qos::TrafficClass::Voice,
            ) {
                qos_flows.push(flow);
            }
        }
        let clock_id = rand::random::<u64>() & 0x7fff_ffff_ffff_ffff;
        let received = Arc::new(AtomicU64::new(0));
        let rx = received.clone();
        let cancel = Cancellation::default();
        let stop = cancel.clone();
        let worker = thread::Builder::new()
            .name("airplay-ptp".into())
            .spawn(move || {
                #[cfg(windows)]
                let _priority = crate::wasapi::Mmcss::new();
                let _qos_flows = qos_flows;
                let mut seq = 0u16;
                let mut last_announce = Instant::now() - Duration::from_secs(2);
                let mut next_sync = Instant::now();
                let mut buf = [0u8; 2048];
                while !stop.is_cancelled() {
                    let now = Instant::now();
                    if now >= next_sync {
                        for peer in &peers {
                            let (sync, follow) = sync_pair(clock_id, seq, clock.now_ns());
                            let _ = event.send_to(&sync, (*peer, 319));
                            let _ = general.send_to(&follow, (*peer, 320));
                            if now.duration_since(last_announce) >= Duration::from_secs(1) {
                                let _ = general.send_to(
                                    &announce(clock_id, seq, clock.now_ns()),
                                    (*peer, 320),
                                );
                            }
                        }
                        if now.duration_since(last_announce) >= Duration::from_secs(1) {
                            last_announce = now;
                        }
                        seq = seq.wrapping_add(1);
                        next_sync = now + Duration::from_millis(125);
                    }
                    for socket in [&event, &general] {
                        while let Ok((n, addr)) = socket.recv_from(&mut buf) {
                            let t_recv = clock.now_ns();
                            if !peers.contains(&addr.ip()) || n < 34 || buf[1] & 0xf != 2 {
                                continue;
                            }
                            let length = u16::from_be_bytes([buf[2], buf[3]]) as usize;
                            if length > n || length < 34 {
                                continue;
                            }
                            rx.fetch_add(1, Ordering::Relaxed);
                            let kind = buf[0] & 0xf;
                            if (kind == 1 || kind == 2) && length >= 44 {
                                if kind == 1 {
                                    let response = delay_resp(clock_id, &buf[..length], t_recv);
                                    let _ = general.send_to(&response, (addr.ip(), 320));
                                } else {
                                    let response = pdelay_resp(clock_id, &buf[..length], t_recv);
                                    let t3 = clock.now_ns();
                                    let follow = pdelay_follow_up(clock_id, &buf[..length], t3);
                                    let _ = event.send_to(&response, (addr.ip(), 319));
                                    let _ = general.send_to(&follow, (addr.ip(), 320));
                                }
                            }
                        }
                    }
                    thread::sleep(Duration::from_millis(1));
                }
            })?;
        Ok(Self {
            clock_id,
            received,
            cancel,
            worker: Some(worker),
        })
    }
}
impl Drop for PtpMaster {
    fn drop(&mut self) {
        self.cancel.cancel();
        if let Some(worker) = self.worker.take() {
            let _ = worker.join();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn ts_at(buf: &[u8], start: usize) -> u64 {
        let secs = u64::from_be_bytes([
            0, 0, buf[start], buf[start + 1], buf[start + 2],
            buf[start + 3], buf[start + 4], buf[start + 5],
        ]);
        let nanos = u32::from_be_bytes([
            buf[start + 6], buf[start + 7], buf[start + 8], buf[start + 9],
        ]);
        secs * 1_000_000_000 + u64::from(nanos)
    }

    #[test]
    fn wire_clock_and_lengths() {
        let id = 0x1234567812345678;
        let (s, f) = sync_pair(id, 65535, 1234567890);
        assert_eq!(&s[20..28], &id.to_be_bytes());
        assert_eq!(s.len(), 44);
        assert_eq!(f.len(), 96);
        assert_eq!(&f[34..44], &[0, 0, 0, 0, 0, 1, 13, 251, 56, 210]);
        assert_eq!(announce(id, 0, 0).len(), 76);
        assert_eq!(u16::from_be_bytes([s[6], s[7]]), 0x0608);
        assert_eq!(u16::from_be_bytes([f[6], f[7]]), 0x0408);
    }

    #[test]
    fn announce_clock_quality_is_realistic_and_keeps_priority_class() {
        let a = announce(0x1122334455667788, 7, 1_000_000_005);
        assert_eq!(a[47], 96, "priority1 changed");
        assert_eq!(a[48], 248, "clockClass changed");
        assert_eq!(a[49], 0x23, "clockAccuracy should be realistic, not 0xfe");
        assert_eq!(u16::from_be_bytes([a[50], a[51]]), 0x436A);
        assert_eq!(u16::from_be_bytes([a[6], a[7]]), 0x0408);
    }

    #[test]
    fn pdelay_and_delay_response_wire_flags_and_timestamps() {
        let master_id = 0x1234567812345678u64;
        let peer_id = 0xCAFEBABE12345678u64;
        let t_recv = 1_700_000_000_123_456_789u64;
        let t3 = t_recv + 250_000;

        let mut req = header(2, 44, peer_id, 0xBEEF, 0x0408, -3);
        req[28..30].copy_from_slice(&7u16.to_be_bytes());
        let resp = pdelay_resp(master_id, &req, t_recv);
        let fup = pdelay_follow_up(master_id, &req, t3);

        assert_eq!(resp.len(), 54);
        assert_eq!(resp[0] & 0x0f, 3, "Pdelay_Resp messageType");
        assert_eq!(resp[1] & 0x0f, 2, "versionPTP must stay 2");
        assert_eq!(&resp[2..4], &54u16.to_be_bytes());
        assert_eq!(u16::from_be_bytes([resp[6], resp[7]]), 0x0408);
        assert_eq!(resp[6] & 0x02, 0, "Pdelay_Resp must not set two-step flag");
        assert_eq!(&resp[20..28], &master_id.to_be_bytes());
        assert_eq!(u16::from_be_bytes([resp[30], resp[31]]), 0xBEEF);
        assert_eq!(ts_at(&resp, 34), t_recv, "requestReceiptTimestamp must be t_recv");
        assert_eq!(&resp[44..54], &req[20..30], "requestingPortIdentity");

        assert_eq!(fup[0] & 0x0f, 10, "Pdelay_Resp_Follow_Up messageType");
        assert_eq!(fup[1], 2);
        assert_eq!(u16::from_be_bytes([fup[6], fup[7]]), 0x0408);
        assert_eq!(u16::from_be_bytes([fup[30], fup[31]]), 0xBEEF);
        assert_eq!(ts_at(&fup, 34), t3, "responseOriginTimestamp must be t3");
        assert_eq!(&fup[44..54], &req[20..30]);

        let dreq = header(1, 44, peer_id, 42, 0x0408, -3);
        let dresp = delay_resp(master_id, &dreq, t_recv);
        assert_eq!(dresp[0] & 0x0f, 9, "Delay_Resp messageType");
        assert_eq!(dresp[1], 2);
        assert_eq!(u16::from_be_bytes([dresp[6], dresp[7]]), 0x0408);
        assert_eq!(u16::from_be_bytes([dresp[30], dresp[31]]), 42);
        assert_eq!(ts_at(&dresp, 34), t_recv, "receiveTimestamp must be t_recv");
    }
}

