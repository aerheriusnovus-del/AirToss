//! AirPlay member orchestration and live WASAPI loopback streaming.
use crate::{
    auth,
    clock::{Clock, PtpMaster},
    crypto::derive,
    rtp::{self, FRAMES, PCM_BYTES, Packetizer},
    rtsp::{Cancellation, Connection},
    transport::{
        EventWorker, Fault, FeedbackTiming, FeedbackWorker, Health, MediaSchedule, MediaTransport,
    },
};
use anyhow::{Context, Result, ensure};
use plist::{Dictionary, Value};
use serde::Deserialize;
use serde_json::{Value as Json, json};
use std::{
    net::{IpAddr, SocketAddr, UdpSocket},
    sync::atomic::Ordering,
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
use uuid::Uuid;

#[derive(Clone, Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Peer {
    pub host: IpAddr,
    #[serde(default = "default_port")]
    pub port: u16,
    #[serde(default)]
    pub codecs: Vec<u8>,
    #[serde(default)]
    pub credentials: Option<crate::auth::Credentials>,
}
fn default_port() -> u16 {
    7000
}
fn default_sample_rate() -> u32 {
    44100
}
#[derive(Clone, Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct StreamOptions {
    pub peers: Vec<Peer>,
    #[serde(default)]
    pub capture_endpoint: Option<String>,
    pub latency_ms: u32,
    pub gain: f32,
    #[serde(default)]
    pub fade_ms: u32,
    #[serde(default = "default_sample_rate")]
    pub sample_rate: u32,
    #[serde(default = "default_timing")]
    pub timing: String,
    #[serde(default)]
    pub group_id: Option<String>,
    #[serde(default)]
    pub force_takeover: bool,
    #[serde(default)]
    pub sender_id: Option<String>,
    #[serde(default)]
    pub setup_timeout_ms: Option<u32>,
    #[serde(default)]
    pub initial_extra_ms: u32,
    #[serde(default = "default_latency_profile")]
    pub latency_profile: String,
}
fn default_latency_profile() -> String {
    "balanced".into()
}
const DEFAULT_SETUP_TIMEOUT_MS: u32 = 12_000;
fn default_timing() -> String {
    "ptp".into()
}
impl StreamOptions {
    pub fn validate(&self) -> Result<()> {
        ensure!(
            !self.peers.is_empty() && self.peers.len() <= 2,
            "stream supports one device or one stereo pair"
        );
        ensure!(
            self.peers.iter().all(|p| p.host.is_ipv4() && p.port > 0),
            "IPv4 endpoint required"
        );
        if self.peers.len() == 2 {
            ensure!(self.peers[0].host != self.peers[1].host, "duplicate peer");
        }
        ensure!(
            (0..=2000).contains(&self.latency_ms),
            "latency must be 0..2000 ms"
        );
        ensure!(
            self.gain.is_finite() && (0.0..=1.0).contains(&self.gain),
            "gain must be 0..1"
        );
        ensure!(self.fade_ms <= 200, "fade must not exceed 200 ms");
        ensure!(
            self.initial_extra_ms <= crate::latency::MAX_EXTRA_MS,
            "initial_extra_ms exceeds max extra delay"
        );
        ensure!(
            crate::latency::LatencyProfile::parse(&self.latency_profile).is_some(),
            "invalid latency_profile"
        );
        ensure!(
            self.timing == "ptp" || self.timing == "ntp",
            "timing must be ptp or ntp"
        );
        ensure!(
            crate::rtp::SUPPORTED_RATES.contains(&self.sample_rate),
            "sample rate must be 44100 or 48000"
        );
        if let Some(ms) = self.setup_timeout_ms {
            ensure!(
                (2_000..=60_000).contains(&ms),
                "setup timeout must be 2000..60000 ms"
            );
        }
        Ok(())
    }
    pub fn setup_timeout(&self) -> Duration {
        Duration::from_millis(u64::from(
            self.setup_timeout_ms.unwrap_or(DEFAULT_SETUP_TIMEOUT_MS),
        ))
    }
}
fn redact_shk_values(text: &str) -> String {
    let lower = text.to_ascii_lowercase();
    let bytes = text.as_bytes();
    let mut out = String::with_capacity(text.len());
    let mut cursor = 0usize;
    while let Some(found) = lower[cursor..].find("shk") {
        let key_at = cursor + found;
        out.push_str(&text[cursor..key_at + 3]);
        let mut p = key_at + 3;
        while p < bytes.len() && matches!(bytes[p], 9 | 32 | 34 | 39 | 58 | 61) {
            p += 1;
        }
        out.push_str(&text[key_at + 3..p]);
        let rest = &text[p..];
        let value_len = if rest.starts_with("Data(") {
            rest.find(')').map_or(rest.len(), |i| i + 1)
        } else {
            rest.find(|c: char| c.is_whitespace() || matches!(c, ',' | '}' | ']' | ';')).unwrap_or(rest.len())
        };
        if value_len >= 6 {
            out.push_str("<redacted>");
            cursor = p + value_len;
        } else {
            cursor = p;
        }
    }
    out.push_str(&text[cursor..]);
    out
}

fn stage_fault(host: IpAddr, channel: &str, stage: &str, error: anyhow::Error) -> anyhow::Error {
    if let Some(fault) = error.downcast_ref::<Fault>() {
        let mut cloned = fault.clone();
        cloned.message = redact_shk_values(&cloned.message);
        return cloned.into();
    }
    let contextual = error.context(stage.to_owned());
    let mut fault = Fault::from_error(host, channel, &contextual);
    fault.message = redact_shk_values(&fault.message);
    fault.into()
}

fn dictionary(items: Vec<(&str, Value)>) -> Value {
    Value::Dictionary(
        items
            .into_iter()
            .map(|(k, v)| (k.to_owned(), v))
            .collect::<Dictionary>(),
    )
}
fn string(s: impl Into<String>) -> Value {
    Value::String(s.into())
}
fn number(n: u64) -> Value {
    Value::Integer(n.into())
}
fn get_port(value: &Value, key: &str) -> Result<u16> {
    let p = value
        .as_dictionary()
        .and_then(|d| d.get(key))
        .and_then(Value::as_unsigned_integer)
        .context(format!("missing {key}"))?;
    ensure!(p > 0 && p <= 65535, "invalid {key}");
    Ok(p as u16)
}

struct NtpServer {
    port: u16,
    cancel: Cancellation,
    worker: Option<JoinHandle<()>>,
}
impl NtpServer {
    fn start(peers: Vec<IpAddr>, clock: Clock) -> Result<Self> {
        let sock = UdpSocket::bind("0.0.0.0:0")?;
        crate::transport::disable_udp_connreset(&sock);
        let port = sock.local_addr()?.port();
        sock.set_read_timeout(Some(Duration::from_millis(100)))?;
        let cancel = Cancellation::default();
        let stop = cancel.clone();
        let worker = thread::spawn(move || {
            let mut buf = [0; 128];
            while !stop.is_cancelled() {
                if let Ok((n, addr)) = sock.recv_from(&mut buf) {
                    if n != 32 || !peers.contains(&addr.ip()) || buf[1] & 0x7f != 0x52 {
                        continue;
                    }
                    let received = clock.now_ns();
                    let mut out = vec![0x80, 0xd3, 0, 7, 0, 0, 0, 0];
                    out.extend_from_slice(&buf[24..32]);
                    out.extend(rtp::ntp(received));
                    out.extend(rtp::ntp(clock.now_ns()));
                    let _ = sock.send_to(&out, addr);
                }
            }
        });
        Ok(Self {
            port,
            cancel,
            worker: Some(worker),
        })
    }
}
impl Drop for NtpServer {
    fn drop(&mut self) {
        self.cancel.cancel();
        if let Some(w) = self.worker.take() {
            let _ = w.join();
        }
    }
}
pub const RECEIVER_SESSION_ACTIVE_FLAG: u64 = 1u64 << 17;

pub fn is_receiver_busy(flags: u64) -> bool {
    (flags & RECEIVER_SESSION_ACTIVE_FLAG) != 0
}

struct Member {
    peer: Peer,
    conn: std::sync::Arc<std::sync::Mutex<Connection>>,
    events: Option<EventWorker>,
    feedback: Option<FeedbackWorker>,
    health: Health,
    media: MediaTransport,
    uri: String,
    remote_control: u16,
    ready: bool,
    closed: bool,
    session_started: bool,
}
impl Member {
    fn connect(
        peer: &Peer,
        options: &StreamOptions,
        clock_id: Option<u64>,
        ntp_port: u16,
        initial_rtp: u32,
        cancel: Cancellation,
        emit: &dyn Fn(Json),
    ) -> Result<Self> {
        let mut conn = Connection::connect(SocketAddr::new(peer.host, peer.port), cancel)
            .map_err(|e| stage_fault(peer.host, "connect", "connect RTSP endpoint", e))?;
        conn.set_timeout(options.setup_timeout())
            .map_err(|e| stage_fault(peer.host, "connect", "configure setup timeout", e))?;
        let local = conn
            .local_addr()
            .map_err(|e| stage_fault(peer.host, "connect", "read local address", e))?
            .ip();
        let ssrc = rand::random::<u32>();
        let uri = format!("rtsp://{local}/{ssrc}");
        emit(json!({"event":"phase","host":peer.host,"phase":"info"}));
        let info = conn
            .request("GET", "/info", &[], &[])
            .and_then(|m| m.plist())
            .map_err(|e| stage_fault(peer.host, "info", "info stage (GET /info)", e))?;
        let capabilities = info.as_dictionary().context("info is not a dictionary")?;
        let status_flags = capabilities
            .get("statusFlags")
            .and_then(Value::as_unsigned_integer)
            .unwrap_or(0);
        emit(
            json!({"event":"peer_info","host":peer.host,"model":capabilities.get("model").and_then(Value::as_string),"source_version":capabilities.get("sourceVersion").and_then(Value::as_string),"status_flags":status_flags}),
        );
        if !options.force_takeover && is_receiver_busy(status_flags) {
            return Err(Fault::new(
                peer.host,
                "setup",
                "speaker_busy",
                false,
                "Speaker is currently in use by another AirPlay sender",
            )
            .into());
        }
        emit(json!({"event":"phase","host":peer.host,"phase":"authenticate"}));
        let device_id = capabilities
            .get("deviceID")
            .and_then(Value::as_string)
            .unwrap_or("");
        let saved = if let Some(creds) = peer.credentials.clone() {
            Some(creds)
        } else if device_id.is_empty() {
            None
        } else {
            #[cfg(windows)]
            {
                crate::credentials::load(&crate::credentials::directory(), device_id)?
            }
            #[cfg(not(windows))]
            {
                None
            }
        };
        let secret = (if let Some(credentials) = saved {
            auth::verify(&mut conn, &credentials)
        } else {
            auth::transient(&mut conn)
        })
        .map_err(|error| {
            let error = error.context("authenticate stage (pair verify/transient)");
            let mut fault = Fault::from_error(peer.host, "authentication", &error);
            if fault.code == "protocol_error" {
                fault.code = "authentication_failed".into();
            }
            fault.message = redact_shk_values(&fault.message);
            fault
        })?;
        emit(json!({"event":"phase","host":peer.host,"phase":"authenticated"}));
        let control = UdpSocket::bind(SocketAddr::new(local, 0))?;
        control.set_nonblocking(true)?;
        let audio = UdpSocket::bind(SocketAddr::new(local, 0))?;
        let audio_key = derive(&secret, "Events-Salt", "Events-Write-Encryption-Key");
        let rate = options.sample_rate;
        let mut packetizer = Packetizer::with_rate(audio_key, rand::random(), initial_rtp, ssrc, rate);
        let use_alac =
            !peer.codecs.is_empty() && !peer.codecs.contains(&0) && peer.codecs.contains(&1);
        ensure!(
            peer.codecs.is_empty() || peer.codecs.contains(&0) || use_alac,
            "receiver supports neither PCM nor ALAC"
        );
        if use_alac {
            packetizer.enable_alac();
        }
        let mut member = Self {
            peer: peer.clone(),
            conn: std::sync::Arc::new(std::sync::Mutex::new(conn)),
            events: None,
            feedback: None,
            health: Health::default(),
            media: MediaTransport::new(packetizer, audio, control, SocketAddr::new(peer.host, 0))?,
            uri,
            remote_control: 0,
            ready: false,
            closed: false,
            session_started: false,
        };
        // RAII owns the connection before SETUP so partial handshakes are torn down too.
        let sender_id = options
            .sender_id
            .as_deref()
            .filter(|s| !s.is_empty())
            .unwrap_or("02:57:32:41:50:01");
        let mut setup = vec![
            ("deviceID", string(sender_id)),
            ("macAddress", string(sender_id)),
            ("name", string("AirToss")),
            ("sessionUUID", string(Uuid::new_v4().to_string())),
            ("timingProtocol", string(options.timing.to_uppercase())),
            ("isMultiSelectAirPlay", Value::Boolean(true)),
            ("groupContainsGroupLeader", Value::Boolean(false)),
            ("senderSupportsRelay", Value::Boolean(false)),
        ];
        if let Some(group) = &options.group_id {
            setup.push(("groupUUID", string(group)));
        }
        if let Some(id) = clock_id {
            let peer_info = dictionary(vec![
                ("ID", string(Uuid::new_v4().to_string())),
                ("DeviceType", number(0)),
                ("ClockID", number(id)),
                ("SupportsClockPortMatchingOverride", Value::Boolean(false)),
                ("Addresses", Value::Array(vec![string(local.to_string())])),
            ]);
            setup.push(("timingPeerInfo", peer_info.clone()));
            setup.push(("timingPeerList", Value::Array(vec![peer_info])));
        } else {
            setup.push(("timingPort", number(ntp_port as u64)));
        }
        emit(
            json!({"event":"phase","host":peer.host,"phase":"setup_session","timing":options.timing}),
        );
        let response = member
            .conn
            .lock()
            .unwrap()
            .plist_request("SETUP", &member.uri, &dictionary(setup))
            .and_then(|m| m.plist())
            .map_err(|e| stage_fault(peer.host, "setup_session", "setup_session stage (initial SETUP)", e))?;
        member.session_started = true;
        let event_port = get_port(&response, "eventPort")
            .map_err(|e| stage_fault(peer.host, "setup_session", "setup_session eventPort", e))?;
        member.events = Some(
            EventWorker::connect(
                SocketAddr::new(peer.host, event_port),
                &secret,
                member.health.clone(),
            )
            .map_err(|e| stage_fault(peer.host, "setup_session", "setup_session events channel", e))?,
        );
        if clock_id.is_some() {
            let mut peers: Vec<Value> = options
                .peers
                .iter()
                .map(|p| string(p.host.to_string()))
                .collect();
            peers.push(string(local.to_string()));
            member
                .conn
                .lock()
                .unwrap()
                .plist_request("SETPEERS", &member.uri, &Value::Array(peers))
                .map_err(|e| stage_fault(peer.host, "setup_session", "setup_session SETPEERS", e))?;
        }
        let latency = (options.latency_ms as u64 * rate as u64) / 1000;
        let stream = dictionary(vec![
            ("audioFormat", number(crate::rtp::audio_format(use_alac, rate))),
            ("audioMode", string("default")),
            ("controlPort", number(member.media.control_port()? as u64)),
            ("ct", number(if use_alac { 2 } else { 1 })),
            ("isMedia", Value::Boolean(true)),
            ("latencyMin", number(latency)),
            ("latencyMax", number(latency)),
            ("shk", Value::Data(audio_key.to_vec())),
            ("spf", number(FRAMES as u64)),
            ("sr", number(rate as u64)),
            ("type", number(96)),
            ("supportsDynamicStreamID", Value::Boolean(false)),
            ("streamConnectionID", number(ssrc as u64)),
        ]);
        emit(
            json!({"event":"phase","host":peer.host,"phase":"setup_audio","requested_latency_ms":options.latency_ms}),
        );
        let response = member
            .conn
            .lock()
            .unwrap()
            .plist_request(
                "SETUP",
                &member.uri,
                &dictionary(vec![("streams", Value::Array(vec![stream]))]),
            )
            .and_then(|m| m.plist())
            .map_err(|e| stage_fault(peer.host, "setup_audio", "setup_audio stage (stream SETUP)", e))?;
        let stream = response
            .as_dictionary()
            .and_then(|d| d.get("streams"))
            .and_then(Value::as_array)
            .and_then(|a| a.first())
            .context("missing stream response")
            .map_err(|e| stage_fault(peer.host, "setup_audio", "setup_audio response", e))?;
        member.remote_control = get_port(stream, "controlPort")
            .map_err(|e| stage_fault(peer.host, "setup_audio", "setup_audio controlPort", e))?;
        let data_port = get_port(stream, "dataPort")
            .map_err(|e| stage_fault(peer.host, "setup_audio", "setup_audio dataPort", e))?;
        member.media.set_control_port(member.remote_control);
        member
            .media
            .connect_audio(SocketAddr::new(peer.host, data_port))
            .map_err(|e| stage_fault(peer.host, "setup_audio", "setup_audio connect media", e))?;
        let receiver_latency = stream
            .as_dictionary()
            .and_then(|d| d.get("latencyMin"))
            .and_then(Value::as_unsigned_integer);
        let effective_latency = receiver_latency
            .filter(|v| *v > 0 && *v <= rate as u64 * 10)
            .map(|samples| Duration::from_nanos(samples * 1_000_000_000 / rate as u64));
        member.media.configure_latency(
            effective_latency.unwrap_or(Duration::from_millis(u64::from(options.latency_ms))),
            effective_latency.is_none(),
        );
        emit(
            json!({"event":"negotiated","host":peer.host,"data_port":data_port,"codec":if use_alac{"alac"}else{"pcm"},"sample_rate":rate,"control_port":member.remote_control,"requested_latency_ms":options.latency_ms,"receiver_latency_min_samples":stream.as_dictionary().and_then(|d|d.get("latencyMin")).and_then(Value::as_unsigned_integer),"measured_latency_ms":null}),
        );
        Ok(member)
    }
    fn record(&mut self) -> Result<()> {
        let headers = [
            ("Range", "npt=0-".into()),
            (
                "RTP-Info",
                format!(
                    "seq={};rtptime={}",
                    self.media.packetizer.seq, self.media.packetizer.timestamp
                ),
            ),
        ];
        self.conn
            .lock()
            .unwrap()
            .request("RECORD", &self.uri, &headers, &[])?;
        self.conn
            .lock()
            .unwrap()
            .request("FLUSH", &self.uri, &headers, &[])?;
        self.ready = true;
        Ok(())
    }
    fn start_feedback(&mut self, now: Instant) -> Result<()> {
        self.media.reset_watchdog(now);
        self.feedback = Some(FeedbackWorker::start(
            self.conn.clone(),
            self.peer.host.to_string(),
            self.health.clone(),
            FeedbackTiming::default(),
        )?);
        Ok(())
    }
    fn metrics(&self) -> Json {
        json!({"host":self.peer.host, "media":self.media.metrics(), "health":self.health.snapshot()})
    }
    fn close(&mut self) {
        if self.closed {
            return;
        }
        self.closed = true;
        self.feedback.take();
        if self.session_started && self.health.check().is_ok() {
            let _ = self.conn.lock().unwrap().finish_session(&self.uri);
        }
        self.events.take();
        self.ready = false;
    }
}
impl Drop for Member {
    fn drop(&mut self) {
        self.close();
    }
}

#[cfg(windows)]
struct LoopbackInit(Option<JoinHandle<Result<crate::live::Loopback>>>);
#[cfg(windows)]
impl LoopbackInit {
    fn take_joined(&mut self) -> Result<crate::live::Loopback> {
        self.0
            .take()
            .context("loopback worker missing")?
            .join()
            .map_err(|_| anyhow::anyhow!("loopback worker panicked"))?
    }
}
pub fn probe_info(host: IpAddr, port: u16, cancel: Cancellation) -> Result<Json> {
    let mut conn = Connection::connect(SocketAddr::new(host, port), cancel)?;
    let info = conn.request("GET", "/info", &[], &[])?.plist()?;
    let dict = info.as_dictionary().context("info is not a dictionary")?;
    let status_flags = dict
        .get("statusFlags")
        .and_then(Value::as_unsigned_integer)
        .unwrap_or(0);
    Ok(json!({
        "host": host,
        "port": port,
        "device_id": dict.get("deviceID").and_then(Value::as_string),
        "model": dict.get("model").and_then(Value::as_string),
        "name": dict.get("name").and_then(Value::as_string),
        "source_version": dict.get("sourceVersion").and_then(Value::as_string),
        "status_flags": status_flags,
        "busy": is_receiver_busy(status_flags),
    }))
}

#[cfg(windows)]
impl crate::audio_source::AudioSource for crate::live::Loopback {
    fn ready(&self) -> Result<bool> {
        self.ready()
    }
    fn trim_to_target(&self) {
        self.trim_to_target()
    }
    fn discard_stale(&self) {
        self.discard_stale()
    }
    fn packet_into(&self, gain: f32, out: &mut [u8]) -> Result<Option<u64>> {
        self.packet_into(gain, out)
    }
    fn packet_with_envelope(&self, gain: f32, from: f32, to: f32, out: &mut [u8]) -> Result<Option<u64>> {
        self.packet_with_envelope(gain, from, to, out)
    }
    fn metrics(&self) -> Json {
        serde_json::to_value(self.metrics()).unwrap_or(Json::Null)
    }
    fn set_receiver_latency_ms(&self, ms: f64) {
        self.set_receiver_latency_ms(ms)
    }
    fn set_prefill_extra_ms(&self, ms: u32) {
        self.set_prefill_extra_ms(ms)
    }
    fn latency_status(&self) -> Option<crate::audio_source::LatencyStatusView> {
        self.latency_status()
    }
}

#[cfg(windows)]
impl Drop for LoopbackInit {
    fn drop(&mut self) {
        if let Some(handle) = self.0.take() {
            let _ = handle.join();
        }
    }
}

#[cfg(windows)]
pub fn run_with_volume(
    options: StreamOptions,
    cancel: Cancellation,
    gain: std::sync::Arc<std::sync::atomic::AtomicU32>,
    fade_out: std::sync::Arc<std::sync::atomic::AtomicU32>,
    extra_delay_ms: std::sync::Arc<std::sync::atomic::AtomicU32>,
    volume: crate::volume::Control,
    emit: impl Fn(Json),
) -> Result<()> {
    let mailbox = std::sync::Arc::new(crate::audio_source::LatencyMailbox::new(
        options.initial_extra_ms,
        &options.latency_profile,
    ));
    run_with_volume_shared(options, cancel, gain, fade_out, extra_delay_ms, mailbox, volume, emit)
}

#[cfg(windows)]
pub fn run_with_volume_shared(
    options: StreamOptions,
    cancel: Cancellation,
    gain: std::sync::Arc<std::sync::atomic::AtomicU32>,
    fade_out: std::sync::Arc<std::sync::atomic::AtomicU32>,
    extra_delay_ms: std::sync::Arc<std::sync::atomic::AtomicU32>,
    mailbox: std::sync::Arc<crate::audio_source::LatencyMailbox>,
    volume: crate::volume::Control,
    emit: impl Fn(Json),
) -> Result<()> {
    options.validate()?;
    let endpoint = options.capture_endpoint.clone();
    let rate = options.sample_rate;
    let initial_extra_ms = options.initial_extra_ms;
    let profile = options.latency_profile.clone();
    let init_cancel = cancel.clone();
    let worker_mailbox = mailbox.clone();
    let mut loopback_init = LoopbackInit(Some(thread::spawn(move || {
        crate::live::Loopback::start_with_config(
            endpoint,
            rate,
            Some(init_cancel),
            extra_delay_ms,
            initial_extra_ms,
            &profile,
            worker_mailbox,
            options.latency_ms,
        )
    })));
    run_inner(options, move || loopback_init.take_joined(), cancel, gain, fade_out, volume, Some(mailbox), emit)
}

pub fn run_with_source<S: crate::audio_source::AudioSource>(
    options: StreamOptions,
    source: S,
    cancel: Cancellation,
    gain: std::sync::Arc<std::sync::atomic::AtomicU32>,
    volume: crate::volume::Control,
    emit: impl Fn(Json),
) -> Result<()> {
    options.validate()?;
    run_inner(options, move || Ok(source), cancel, gain, Default::default(), volume, None, emit)
}

fn next_latency_lifecycle(
    view_settled: bool,
    view_failed: bool,
    up_to_date: bool,
    announced_generation: Option<u64>,
    terminal_generation: Option<u64>,
    view_generation: u64,
    millis_since_progress: u128,
) -> Option<&'static str> {
    if announced_generation != Some(view_generation) {
        if view_failed && up_to_date {
            return Some("Failed");
        }
        if view_settled && up_to_date {
            return Some("Settled");
        }
        return Some("Started");
    }
    if view_failed {
        if up_to_date && terminal_generation != Some(view_generation) {
            return Some("Failed");
        }
        return None;
    }
    if view_settled {
        if up_to_date && terminal_generation != Some(view_generation) {
            return Some("Settled");
        }
        return None;
    }
    if millis_since_progress >= 200 {
        return Some("Progress");
    }
    None
}

fn latency_transition_json(
    view: &crate::audio_source::LatencyStatusView,
    lifecycle: &str,
) -> Json {
    json!({
        "event": "latency_transition",
        "lifecycle": lifecycle,
        "state": view.phase,
        "request_id": view.request_id,
        "extra_target_ms": view.target_extra_ms,
        "applied_extra_ms": view.applied_extra_ms,
        "estimated_effective_latency_ms": view.estimated_effective_latency_ms,
        "algorithm": view.algorithm,
        "rate_ratio": view.rate_ratio,
        "error_ms": view.error_ms,
        "eta_ms": view.eta_ms,
        "drift_ppm": view.drift_ppm,
        "algorithm_latency_ms": view.algorithm_delay_ms,
        "buffered_queue_ms": view.buffered_queue_ms,
        "receiver_latency_ms": view.receiver_latency_ms,
        "smooth_min_ms": view.smooth_min_ms,
        "user_target_ms": view.user_target_ms,
        "failure_reason": view.failure_reason,
    })
}

fn run_inner<S: crate::audio_source::AudioSource>(
    options: StreamOptions,
    acquire_source: impl FnOnce() -> Result<S>,
    cancel: Cancellation,
    gain: std::sync::Arc<std::sync::atomic::AtomicU32>,
    fade_out: std::sync::Arc<std::sync::atomic::AtomicU32>,
    volume: crate::volume::Control,
    mailbox: Option<std::sync::Arc<crate::audio_source::LatencyMailbox>>,
    emit: impl Fn(Json),
) -> Result<()> {
    #[cfg(windows)]
    let _timer = crate::wasapi::TimerResolution::new();
    #[cfg(windows)]
    let _priority = crate::wasapi::Mmcss::new();
    #[cfg(windows)]
    let waiter = crate::wasapi::HighResWaiter::new();
    let clock = Clock::new();
    let peers: Vec<_> = options.peers.iter().map(|p| p.host).collect();
    let ntp = if options.timing == "ntp" {
        Some(NtpServer::start(peers.clone(), clock.clone())?)
    } else {
        None
    };
    let ntp_port = ntp.as_ref().map_or(0, |n| n.port);
    let ptp = if options.timing == "ptp" {
        Some(PtpMaster::start(peers, clock.clone())?)
    } else {
        None
    };
    let clock_id = ptp.as_ref().map(|p| p.clock_id);
    let initial_rtp = rand::random::<u32>();
    let rate = options.sample_rate;
    let mut members = Vec::new();
    for peer in &options.peers {
        cancel.check()?;
        members.push(
            Member::connect(
                peer,
                &options,
                clock_id,
                ntp_port,
                initial_rtp,
                cancel.clone(),
                &emit,
            )
            .map_err(|e| stage_fault(peer.host, "setup", "member connect", e))?,
        );
    }
    let negotiated_receiver_ms = members
        .first()
        .map(|m| m.media.receiver_latency_ms())
        .unwrap_or(f64::from(options.latency_ms));
    let live = acquire_source()?;
    live.set_receiver_latency_ms(negotiated_receiver_ms);
    live.set_prefill_extra_ms(options.initial_extra_ms);
    let prefill_started = Instant::now();
    let prefill_timeout = Duration::from_millis(u64::from(options.initial_extra_ms) + 3_000)
        .max(Duration::from_millis(2_000))
        .min(Duration::from_millis(12_000));
    emit(json!({
        "event": "phase",
        "phase": "prefill",
        "host": options.peers.first().map(|p| p.host),
        "initial_extra_ms": options.initial_extra_ms,
        "receiver_latency_ms": negotiated_receiver_ms,
    }));
    while !live.ready()? {
        cancel.check()?;
        ensure!(
            prefill_started.elapsed() < prefill_timeout,
            "audio source did not reach prebuffer target (音频源尚未稳定)"
        );
        thread::sleep(Duration::from_millis(2));
    }
    let prefill_ms = prefill_started.elapsed().as_secs_f64() * 1000.0;
    live.trim_to_target();
    for member in &mut members {
        cancel.check()?;
        member
            .record()
            .with_context(|| format!("RECORD {}", member.peer.host))
            .map_err(|error| {
                let mut f = Fault::from_error(member.peer.host, "control", &error);
                f.message = redact_shk_values(&f.message);
                f
            })?;
    }
    let start = Instant::now();
    let latency = options.latency_ms * rate / 1000;
    let mut schedule = MediaSchedule::new(start, rate);
    let mut packets = 0u64;
    for member in &mut members {
        member.start_feedback(start)?;
    }
    let volume_worker = crate::volume::Worker::start(members.iter().map(|m|
        (m.peer.host.to_string(), m.uri.clone(), m.conn.clone())).collect(), volume)?;
    let mut next_metrics = start + Duration::from_secs(1);
    let mut last_marker = 0u64;
    let mut next_sync = start;
    emit(
        json!({"event":"streaming","members":members.len(),"clock_id":clock_id,"first_send_unix_ns":clock.now_ns(),"first_send_qpc_ns":crate::audio_source::monotonic_ns(),"requested_latency_ms":options.latency_ms,"receiver_latency_ms":negotiated_receiver_ms,"initial_extra_ms":options.initial_extra_ms,"prefill_ms":prefill_ms,"sample_rate":rate,"measured_latency_ms":null}),
    );
    let mut announced_generation: Option<u64> = None;
    let mut announced_request_id: Option<String> = None;
    let mut terminal_generation: Option<u64> = None;
    let mut last_progress_emit = Instant::now() - Duration::from_secs(1);
    let mut pcm = vec![0; PCM_BYTES];
    let fade_in_frames = u64::from(options.fade_ms) * u64::from(rate) / 1000;
    let mut audio_frames = 0u64;
    let mut ending = None;
    let outcome = (|| -> Result<()> {
        while !cancel.is_cancelled() {
            for event in volume_worker.events.try_iter() { emit(event); }
            for member in &members {
                for notice in member.health.notices() {
                    emit(notice);
                }
                member.health.check()?;
            }
            let deadline = schedule.deadline();
            let now = Instant::now();
            if now < deadline {
                // Use spare time between new packets for bounded local-send recovery and receiver retransmits.
                for member in &mut members {
                    member.media.service_media_retries(deadline, &member.health)?;
                    if retransmit_window_available(Instant::now(), deadline) {
                        member.media.service_retransmits();
                    }
                }
                let remaining = deadline.saturating_duration_since(Instant::now());
                if !remaining.is_zero() {
                    #[cfg(windows)]
                    waiter.sleep(remaining.min(Duration::from_millis(4)));
                    #[cfg(not(windows))]
                    thread::sleep(remaining.min(Duration::from_millis(2)));
                }
                continue;
            }
            let skipped = schedule.recover(now, true)?;
            if skipped > 0 {
                for member in &mut members {
                    member.media.packetizer.skip_packets(skipped);
                }
                live.discard_stale();
                next_sync = now;
                emit(
                    json!({"event":"warning","code":"sender_late_recovered","channel":"scheduler","host":null,"recovered":true,"skipped_packets":skipped,"message":"Sender discarded expired audio slots and recovered its timeline"}),
                );
            }
            if now >= next_sync {
                for m in &mut members {
                    m.media
                        .sync(clock.now_ns(), clock_id, latency, packets == 0);
                }
                next_sync = now + Duration::from_millis(100);
            }
            let fade_in_level = |frame: u64| {
                if fade_in_frames == 0 { 1.0 } else { (frame as f32 / fade_in_frames as f32).min(1.0) }
            };
            let request = fade_out.swap(0, Ordering::AcqRel);
            if request > 0 && ending.is_none() {
                ending = Some((audio_frames, u64::from(request) * u64::from(rate) / 1000, fade_in_level(audio_frames)));
            }
            let level = |frame: u64| match ending {
                Some((start, duration, from)) =>
                    from * (1.0 - frame.saturating_sub(start) as f32 / duration.max(1) as f32).max(0.0),
                None => fade_in_level(frame),
            };
            let next_frame = audio_frames + (PCM_BYTES / 4) as u64;
            let marker = live.packet_with_envelope(
                f32::from_bits(gain.load(Ordering::Relaxed)), level(audio_frames), level(next_frame), &mut pcm,
            )?;
            audio_frames = next_frame;
            if let Some(qpc) = marker {
                if qpc.saturating_sub(last_marker) > 200_000_000 {
                    emit(
                        json!({"event":"audio_onset","capture_qpc_ns":qpc,"send_qpc_ns":crate::audio_source::monotonic_ns()}),
                    );
                }
                last_marker = qpc;
            }
            // Every member gets new media before any member services retransmissions.
            for member in &mut members {
                member.media.send(
                    &pcm,
                    packets == 0,
                    Instant::now(),
                    schedule.deadline(),
                    &member.health,
                )?;
            }
            schedule.sent();
            if retransmit_window_available(Instant::now(), schedule.deadline()) {
                for member in &mut members {
                    member.media.service_retransmits();
                }
            }
            packets += 1;
            // Diagnostics follow this slot's media instead of delaying its send.
            if let Some(view) = live.latency_status() {
                let latest_mb_gen = mailbox.as_ref().map_or(view.applied_generation, |m| m.current().generation);
                let up_to_date = view.applied_generation == latest_mb_gen;
                let since_progress = last_progress_emit.elapsed().as_millis();
                let view_failed = view.phase == "Failed";
                if let Some(lifecycle) = next_latency_lifecycle(
                    view.is_settled,
                    view_failed,
                    up_to_date,
                    announced_generation,
                    terminal_generation,
                    view.applied_generation,
                    since_progress,
                ) {
                    if lifecycle == "Started" {
                        if let Some(prev_req) = announced_request_id.as_ref() {
                            if view.request_id.as_ref() != Some(prev_req) {
                                emit(json!({
                                    "event": "latency_transition",
                                    "lifecycle": "Superseded",
                                    "request_id": prev_req,
                                    "superseded_by": view.request_id,
                                    "state": view.phase,
                                    "extra_target_ms": view.target_extra_ms,
                                    "applied_extra_ms": view.applied_extra_ms,
                                    "estimated_effective_latency_ms": view.estimated_effective_latency_ms,
                                    "eta_ms": 0,
                                }));
                            }
                        }
                        announced_request_id = view.request_id.clone();
                    } else if announced_request_id.is_none() {
                        announced_request_id = view.request_id.clone();
                    }
                    emit(latency_transition_json(&view, lifecycle));
                    announced_generation = Some(view.applied_generation);
                    if matches!(lifecycle, "Settled" | "Failed") {
                        terminal_generation = Some(view.applied_generation);
                    } else {
                        terminal_generation = None;
                    }
                    last_progress_emit = Instant::now();
                }
            }
            if now >= next_metrics {
                emit(json!({"event":"capture_metrics","metrics":live.metrics()}));
                emit(transport_metrics(&members, &schedule));
                next_metrics = now + Duration::from_secs(1);
            }
        }
        Ok(())
    })();
    emit(json!({"event":"capture_metrics","metrics":live.metrics()}));
    for member in &members {
        for notice in member.health.notices() {
            emit(notice);
        }
    }
    emit(transport_metrics(&members, &schedule));
    emit(
        json!({"event":"metrics","packets_per_member":packets,"frames":schedule.frames,"max_send_lateness_us":schedule.max_lateness_us,"retransmits":members.iter().map(|m|m.media.metrics.retransmits_sent).sum::<u64>(),"ptp_packets_received":ptp.as_ref().map(|p|p.received.load(Ordering::Relaxed))}),
    );
    drop(volume_worker);
    for m in &mut members {
        m.close();
    }
    outcome?;
    emit(json!({"event":"stopped","cancelled":cancel.is_cancelled()}));
    Ok(())
}

fn retransmit_window_available(now: Instant, next_deadline: Instant) -> bool {
    next_deadline.saturating_duration_since(now) >= Duration::from_millis(2)
}

fn transport_metrics(members: &[Member], schedule: &MediaSchedule) -> Json {
    json!({"event":"transport_metrics","session_uptime_ms":schedule.start.elapsed().as_millis(),"sender_late_recoveries":schedule.recoveries,"skipped_packets":schedule.skipped_packets,"max_send_lateness_us":schedule.max_lateness_us,"members":members.iter().map(Member::metrics).collect::<Vec<_>>()})
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn retransmit_window_guard_reserves_two_ms_before_deadline() {
        let now = Instant::now();
        assert!(!retransmit_window_available(now, now));
        assert!(!retransmit_window_available(now, now + Duration::from_micros(1999)));
        assert!(retransmit_window_available(now, now + Duration::from_millis(2)));
        assert!(retransmit_window_available(now, now + Duration::from_millis(5)));
    }
    #[test]
    fn latency_lifecycle_never_settles_stale_or_unapplied_generation() {
        assert_eq!(next_latency_lifecycle(false, false, false, None, None, 1, 0), Some("Started"));
        assert_eq!(next_latency_lifecycle(true, false, false, Some(1), None, 1, 0), None);
        assert_eq!(next_latency_lifecycle(true, false, true, Some(1), None, 1, 0), Some("Settled"));
        assert_eq!(next_latency_lifecycle(true, false, true, Some(1), Some(1), 1, 0), None);
        assert_eq!(next_latency_lifecycle(false, false, true, Some(1), Some(1), 1, 199), None);
        assert_eq!(next_latency_lifecycle(false, false, true, Some(1), Some(1), 1, 201), Some("Progress"));
        assert_eq!(next_latency_lifecycle(true, false, true, Some(1), Some(1), 2, 0), Some("Settled"));
        assert_eq!(next_latency_lifecycle(false, true, true, Some(1), None, 1, 0), Some("Failed"));
        assert_eq!(next_latency_lifecycle(false, true, true, Some(1), Some(1), 1, 0), None);
        assert_eq!(next_latency_lifecycle(false, true, false, Some(1), None, 1, 0), None);
        assert_eq!(next_latency_lifecycle(true, false, true, Some(1), None, 1, 0), Some("Settled"));
    }

    #[test]
    fn invalid_stream_options_rejected() {
        let mut o = StreamOptions {
            peers: vec![Peer {
                host: "127.0.0.1".parse().unwrap(),
                port: 7000,
                codecs: Vec::new(),
                credentials: None,
            }],
            capture_endpoint: None,
            latency_ms: 2001,
            gain: 0.5,
            fade_ms: 0,
            sample_rate: 44100,
            timing: "ptp".into(),
            group_id: None,
            force_takeover: false,
            sender_id: None,
            setup_timeout_ms: None,
            initial_extra_ms: 0,
            latency_profile: "balanced".into(),
        };
        assert!(o.validate().is_err());
        o.latency_ms = 200;
        o.gain = 1.5;
        assert!(o.validate().is_err());
        o.gain = f32::NAN;
        assert!(o.validate().is_err());
        o.gain = 1.0;
        assert!(o.validate().is_ok());
        o.latency_ms = 0;
        assert!(o.validate().is_ok());
        o.sample_rate = 48000;
        assert!(o.validate().is_ok());
        o.sample_rate = 96000;
        assert!(o.validate().is_err());
    }

    #[test]
    fn receiver_busy_flag_bit17() {
        assert!(!is_receiver_busy(0));
        assert!(!is_receiver_busy(0x80404));
        assert!(is_receiver_busy(1u64 << 17));
        assert!(is_receiver_busy(0x1a0404));
    }

    fn base_options_json(port: u16) -> Json {
        json!({
            "peers": [{"host": "127.0.0.1", "port": port}],
            "latency_ms": 120,
            "gain": 1.0,
            "timing": "ntp"
        })
    }

    #[test]
    fn setup_timeout_field_serde_and_bounds() {
        let default_opt: StreamOptions = serde_json::from_value(base_options_json(7000)).unwrap();
        assert_eq!(default_opt.setup_timeout_ms, None);
        assert_eq!(default_opt.setup_timeout(), Duration::from_secs(12));
        assert!(default_opt.validate().is_ok());

        let mut explicit_null = base_options_json(7000);
        explicit_null["setup_timeout_ms"] = Json::Null;
        let null_opt: StreamOptions = serde_json::from_value(explicit_null).unwrap();
        assert_eq!(null_opt.setup_timeout_ms, None);

        for (ms, ok) in [
            (0u32, false),
            (1999, false),
            (2000, true),
            (30000, true),
            (60000, true),
            (60001, false),
        ] {
            let mut v = base_options_json(7000);
            v["setup_timeout_ms"] = json!(ms);
            let opt: StreamOptions = serde_json::from_value(v).unwrap();
            assert_eq!(opt.validate().is_ok(), ok, "setup_timeout_ms={ms}");
            if ok {
                assert_eq!(opt.setup_timeout(), Duration::from_millis(u64::from(ms)));
            }
        }
    }

    #[test]
    fn stage_fault_keeps_context_and_redacts_shk() {
        let secret = "0123456789abcdef".repeat(4);
        let err = anyhow::anyhow!("stream SETUP failed: body has shk={secret}");
        let wrapped = err.context("setup_audio stage (stream SETUP)");
        let mapped = stage_fault(
            "127.0.0.1".parse().unwrap(),
            "setup_audio",
            "setup_audio stage (stream SETUP)",
            wrapped,
        );
        let fault = mapped.downcast_ref::<Fault>().unwrap();
        assert_eq!(fault.channel, "setup_audio");
        assert!(fault.message.contains("setup_audio"), "{}", fault.message);
        assert!(!fault.message.contains(&secret), "shk leaked: {}", fault.message);
        assert!(fault.message.contains("<redacted>"));

        let ev = crate::transport::error_event(&mapped);
        assert!(!ev.to_string().contains(&secret));
        assert!(ev["message"].as_str().unwrap().contains("setup_audio stage"));
    }

    fn read_request_blocking(sock: &mut std::net::TcpStream) -> String {
        use std::io::Read;
        sock.set_read_timeout(Some(Duration::from_secs(3))).unwrap();
        let mut buf = Vec::new();
        let mut tmp = [0u8; 2048];
        let head_end = loop {
            if let Some(pos) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
                break pos + 4;
            }
            let n = sock.read(&mut tmp).unwrap();
            assert!(n > 0);
            buf.extend_from_slice(&tmp[..n]);
        };
        let head = String::from_utf8_lossy(&buf[..head_end]).to_string();
        let mut content_len = 0usize;
        for line in head.lines() {
            if let Some((k, v)) = line.split_once(':') {
                if k.eq_ignore_ascii_case("content-length") {
                    content_len = v.trim().parse().unwrap_or(0);
                }
            }
        }
        while buf.len() < head_end + content_len {
            let n = sock.read(&mut tmp).unwrap();
            assert!(n > 0);
            buf.extend_from_slice(&tmp[..n]);
        }
        head
    }

    fn mock_stage_close(fail_after_info: bool) -> (Fault, Json) {
        use std::io::Write;
        use std::net::{Shutdown, TcpListener};
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let server = std::thread::spawn(move || {
            let (mut sock, _) = listener.accept().unwrap();
            let first = read_request_blocking(&mut sock);
            assert!(first.starts_with("GET /info "), "unexpected first: {first}");
            if fail_after_info {
                let mut info = Dictionary::new();
                info.insert("statusFlags".into(), Value::Integer(0u64.into()));
                info.insert("deviceID".into(), Value::String(String::new()));
                let mut body = Vec::new();
                Value::Dictionary(info).to_writer_binary(&mut body).unwrap();
                let hdr = format!(
                    "RTSP/1.0 200 OK\r\nCSeq: 1\r\nContent-Type: application/x-apple-binary-plist\r\nContent-Length: {}\r\n\r\n",
                    body.len()
                );
                sock.write_all(hdr.as_bytes()).unwrap();
                sock.write_all(&body).unwrap();
                sock.flush().unwrap();
                let second = read_request_blocking(&mut sock);
                assert!(second.starts_with("POST "), "expected auth request, got {second}");
            }
            let _ = sock.shutdown(Shutdown::Both);
        });

        let mut v = base_options_json(port);
        v["setup_timeout_ms"] = json!(3000);
        let options: StreamOptions = serde_json::from_value(v).unwrap();
        let peer = options.peers[0].clone();
        let err = Member::connect(
            &peer,
            &options,
            None,
            54321,
            1,
            Cancellation::default(),
            &|_| {},
        )
        .err()
        .expect("expected Member::connect to fail");
        server.join().unwrap();
        let fault = err.downcast_ref::<Fault>().unwrap().clone();
        let event = crate::transport::error_event(&err);
        (fault, event)
    }

    #[test]
    fn peer_close_during_info_reports_info_context() {
        let (fault, event) = mock_stage_close(false);
        assert_eq!(fault.channel, "info");
        assert_eq!(fault.code, "peer_closed");
        assert!(fault.message.contains("GET /info"), "{}", fault.message);
        assert!(fault.message.contains("peer closed connection"), "{}", fault.message);
        assert!(event["message"].as_str().unwrap().contains("GET /info"));
        assert_eq!(event["code"], "peer_closed");
    }

    #[test]
    fn peer_close_during_auth_reports_authenticate_context() {
        let (fault, event) = mock_stage_close(true);
        assert_eq!(fault.channel, "authentication");
        assert!(fault.message.contains("authenticate"), "{}", fault.message);
        assert!(fault.message.contains("peer closed connection"), "{}", fault.message);
        assert!(event["message"].as_str().unwrap().contains("authenticate"));
    }
}
