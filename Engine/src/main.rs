//! Versioned JSONL IPC interface for AirToss audio streaming. stdout is exclusively structured IPC.
// Gate Windows-only binary code at module/item level: an inner `#![cfg(windows)]` would
// strip `main` itself and trigger E0601 on non-Windows unless Cargo.toml gated the bin.
#[cfg(windows)]
mod ipc_output;

#[cfg(windows)]
mod imp {
use super::ipc_output;
use airtoss_engine::{
    audio_source::LatencyMailbox,
    latency::{LatencyProfile, MAX_EXTRA_MS},
    rtsp::Cancellation,
    session::{StreamOptions, run_with_volume_shared},
};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{
    io::{self, BufRead},
    sync::{Arc, OnceLock},
    thread::{self, JoinHandle},
};
static OUTPUT: OnceLock<ipc_output::Sender> = OnceLock::new();
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Request {
    version: u32,
    id: String,
    session_id: String,
    command: String,
    #[serde(default)]
    params: Value,
}
fn send(id: &str, session: &str, mut event: Value) {
    if event["event"] == "error" && event.get("code").is_none() {
        event["code"] = json!("command_error");
        event["host"] = Value::Null;
        event["channel"] = json!("ipc");
        event["retryable"] = json!(false);
        event["command_error"] = json!(true);
    }
    event["version"] = json!(1);
    event["id"] = json!(id);
    event["session_id"] = json!(session);
    OUTPUT.get().expect("IPC writer initialized").send(event);
}
fn send_tick(session: &str, mut event: Value) {
    // Media-loop progress/intermediate ticks are not command replies: omit `id` so the
    // IPC writer classifies them as coalescible instead of must-deliver command responses.
    event["version"] = json!(1);
    event["session_id"] = json!(session);
    OUTPUT.get().expect("IPC writer initialized").send(event);
}
struct Running {
    id: String,
    cancel: Cancellation,
    worker: Option<JoinHandle<()>>,
    gain: std::sync::Arc<std::sync::atomic::AtomicU32>,
    fade_out: std::sync::Arc<std::sync::atomic::AtomicU32>,
    extra_delay_ms: std::sync::Arc<std::sync::atomic::AtomicU32>,
    mailbox: Arc<LatencyMailbox>,
    profile: std::sync::Mutex<String>,
    pending_pin: Option<std::sync::mpsc::Sender<String>>,
    volume: airtoss_engine::volume::Control,
}
fn command_error(id: &str, session: &str, code: &str, message: &str) {
    send(
        id,
        session,
        json!({"event":"error","code":code,"host":Value::Null,"channel":"ipc","retryable":false,"command_error":true,"message":message}),
    );
}
impl Drop for Running {
    fn drop(&mut self) {
        self.cancel.cancel();
        if let Some(worker) = self.worker.take() {
            let _ = worker.join();
        }
    }
}
pub(super) fn run() {
    let _output = ipc_output::Output::start(io::stdout()).expect("IPC writer");
    assert!(OUTPUT.set(_output.sender.clone()).is_ok());
    let mut running: Option<Running> = None;
    // Limit individual IPC commands; no unbounded read_line allocation.
    let mut input = io::stdin().lock();
    let mut bytes = Vec::new();
    loop {
        bytes.clear();
        let mut exceeded = false;
        loop {
            let available = match input.fill_buf() {
                Ok(b) => b,
                Err(_) => return,
            };
            if available.is_empty() {
                break;
            }
            let n = available
                .iter()
                .position(|b| *b == b'\n')
                .map_or(available.len(), |p| p + 1);
            let finished = available[n - 1] == b'\n';
            if bytes.len() + n > 65536 {
                exceeded = true;
            } else if !exceeded {
                bytes.extend_from_slice(&available[..n]);
            }
            input.consume(n);
            if finished {
                break;
            }
        }
        if bytes.is_empty() && !exceeded {
            break;
        }
        if exceeded {
            send(
                "",
                "",
                json!({"event":"error","message":"IPC command exceeds 64KiB"}),
            );
            continue;
        }
        let request: Request = match serde_json::from_slice(&bytes) {
            Ok(r) => r,
            Err(e) => {
                send("", "", json!({"event":"error","message":e.to_string()}));
                continue;
            }
        };
        if request.version != 1 {
            send(
                &request.id,
                &request.session_id,
                json!({"event":"error","message":"unsupported IPC version"}),
            );
            continue;
        }
        match request.command.as_str() {
            "hello" => send(
                &request.id,
                &request.session_id,
                json!({
                    "event":"hello",
                    "engine_version":env!("CARGO_PKG_VERSION"),
                    "mode":"native",
                    "live_loopback":true,
                    "commands":["hello","start","stop","set_gain","set_device_volume","pair","pair_pin","fade_out","experimental_delay","set_latency"],
                    "latency_transition_version":2,
                    "max_extra_ms":MAX_EXTRA_MS,
                    "algorithms":["resample","time_stretch","silence"],
                    "supports_preroll":true,
                    "supports_progress":true,
                    "supported_sample_rates":[44100,48000],
                    "profiles":["quality","balanced","fast","gentle","resample"]
                }),
            ),
            "start" => {
                let options: StreamOptions = match serde_json::from_value(request.params) {
                    Ok(o) => o,
                    Err(e) => {
                        send(
                            &request.id,
                            &request.session_id,
                            json!({"event":"error","message":e.to_string()}),
                        );
                        continue;
                    }
                };
                if let Err(e) = options.validate() {
                    send(
                        &request.id,
                        &request.session_id,
                        json!({"event":"error","message":e.to_string()}),
                    );
                    continue;
                }
                if let Some(old) = running.take() {
                    drop(old);
                }
                let cancel = Cancellation::default();
                let worker_cancel = cancel.clone();
                let session = request.session_id.clone();
                let gain =
                    std::sync::Arc::new(std::sync::atomic::AtomicU32::new(options.gain.to_bits()));
                let worker_gain = gain.clone();
                let fade_out = std::sync::Arc::new(std::sync::atomic::AtomicU32::new(0));
                let worker_fade_out = fade_out.clone();
                let extra_delay_ms = std::sync::Arc::new(std::sync::atomic::AtomicU32::new(0));
                let worker_delay = extra_delay_ms.clone();
                let initial_extra = options.initial_extra_ms;
                extra_delay_ms.store(initial_extra, std::sync::atomic::Ordering::Release);
                let initial_profile = options.latency_profile.clone();
                let mailbox = Arc::new(LatencyMailbox::new(initial_extra, &initial_profile));
                mailbox.post(initial_extra, &initial_profile, &request.id);
                let worker_mailbox = mailbox.clone();
                let volume = airtoss_engine::volume::Control::default();
                let worker_volume = volume.clone();
                let worker = thread::spawn(move || {
                    let emit = |e: Value| {
                        if ipc_output::is_droppable_kind(&e) {
                            send_tick(&request.session_id, e)
                        } else {
                            send(&request.id, &request.session_id, e)
                        }
                    };
                    if let Err(error) = run_with_volume_shared(options, worker_cancel, worker_gain, worker_fade_out, worker_delay, worker_mailbox, worker_volume, emit) {
                        emit(airtoss_engine::transport::error_event(&error));
                    }
                });
                running = Some(Running {
                    id: session,
                    cancel,
                    worker: Some(worker),
                    gain,
                    fade_out,
                    extra_delay_ms,
                    mailbox,
                    profile: std::sync::Mutex::new(initial_profile),
                    pending_pin: None,
                    volume,
                });
            }
            "experimental_delay" | "set_latency" => {
                let is_new = request.command == "set_latency";
                if let Some(r) = running.as_ref().filter(|r| r.id == request.session_id && r.pending_pin.is_none()) {
                    let extra = request.params.get("extra_ms").or_else(|| request.params.get("target_extra_ms")).and_then(Value::as_u64);
                    let profile_name = request.params.get("profile").and_then(Value::as_str).map(str::to_owned).unwrap_or_else(|| {
                        r.profile.lock().unwrap_or_else(|p| p.into_inner()).clone()
                    });
                    let profile = LatencyProfile::parse(&profile_name);
                    match (extra.filter(|ms| *ms <= u64::from(MAX_EXTRA_MS)), profile) {
                        (Some(ms), Some(profile)) => {
                            r.extra_delay_ms.store(ms as u32, std::sync::atomic::Ordering::Release);
                            *r.profile.lock().unwrap_or_else(|p| p.into_inner()) = profile.as_str().to_owned();
                            let request_id = request.params.get("request_id").and_then(Value::as_str).filter(|s| !s.is_empty()).unwrap_or(&request.id);
                            r.mailbox.post(ms as u32, profile.as_str(), request_id);
                            if is_new {
                                let algorithm = if profile == LatencyProfile::Resample { "resample" } else { "time_stretch" };
                                send(&request.id, &request.session_id, json!({"event":"latency_accepted","extra_ms":ms,"request_id":request_id,"algorithm":algorithm,"max_extra_ms":MAX_EXTRA_MS}));
                            } else {
                                send(&request.id, &request.session_id, json!({"event":"experimental_delay_accepted","extra_ms":ms,"request_id":request_id}));
                            }
                        }
                        (None, _) => command_error(&request.id, &request.session_id, "invalid_extra_ms", &format!("extra_ms must be 0..={MAX_EXTRA_MS}")),
                        (_, None) => command_error(&request.id, &request.session_id, "unsupported_profile", "profile must be quality, balanced, fast, gentle or resample"),
                    }
                } else {
                    command_error(&request.id, &request.session_id, "no_active_stream", "no active stream for this session");
                }
            }
            "set_device_volume" => {
                if let Some(r) = running.as_ref().filter(|r| r.id == request.session_id && r.pending_pin.is_none()) {
                    if let (Some(percent), Some(sequence)) = (
                        request.params.get("volume").and_then(Value::as_u64).filter(|v| *v <= 100),
                        request.params.get("sequence").and_then(Value::as_u64).filter(|v| *v > 0)) {
                        r.volume.set(airtoss_engine::volume::Command { sequence, percent: percent as u8 });
                    } else {
                        send(&request.id, &request.session_id, json!({"event":"device_volume_error","message":"invalid device volume command","command_error":true}));
                    }
                }
            }
            "fade_out" => {
                if let Some(r) = running.as_ref().filter(|r| r.id == request.session_id && r.pending_pin.is_none()) {
                    if let Some(ms) = request.params.get("ms").and_then(Value::as_u64).filter(|ms| (1..=200).contains(ms)) {
                        r.fade_out.store(ms as u32, std::sync::atomic::Ordering::Release);
                    }
                }
            }
            "set_gain" => {
                if let Some(r) = running.as_ref().filter(|r| r.id == request.session_id) {
                    if let Some(g) = request
                        .params
                        .get("gain")
                        .and_then(Value::as_f64)
                        .filter(|g| g.is_finite() && (0.0..=1.0).contains(g))
                    {
                        r.gain
                            .store((g as f32).to_bits(), std::sync::atomic::Ordering::Release);
                        send(
                            &request.id,
                            &request.session_id,
                            json!({"event":"gain_changed","gain":g}),
                        );
                    } else {
                        command_error(&request.id, &request.session_id, "invalid_gain", "gain must be 0..1");
                    }
                }
            }
            "pair_pin" => {
                if let Some(r) = running.as_ref().filter(|r| r.id == request.session_id) {
                    if let (Some(channel), Some(pin)) = (
                        &r.pending_pin,
                        request.params.get("pin").and_then(Value::as_str),
                    ) {
                        let _ = channel.send(pin.to_owned());
                    }
                }
            }
            "pair" => {
                let peer: airtoss_engine::session::Peer = match serde_json::from_value(
                    request.params.get("peer").cloned().unwrap_or(Value::Null),
                ) {
                    Ok(peer) => peer,
                    Err(e) => {
                        send(
                            &request.id,
                            &request.session_id,
                            json!({"event":"error","message":e.to_string()}),
                        );
                        continue;
                    }
                };
                if let Some(old) = running.take() {
                    drop(old);
                }
                let cancel = Cancellation::default();
                let child_cancel = cancel.clone();
                let session = request.session_id.clone();
                let (tx, rx) = std::sync::mpsc::channel::<String>();
                let worker = thread::spawn(move || {
                    let result = (|| -> anyhow::Result<()> {
                        let mut conn = airtoss_engine::rtsp::Connection::connect(
                            std::net::SocketAddr::new(peer.host, peer.port),
                            child_cancel.clone(),
                        )?;
                        let info = conn.request("GET", "/info", &[], &[])?.plist()?;
                        let device_id = info
                            .as_dictionary()
                            .and_then(|d| d.get("deviceID"))
                            .and_then(plist::Value::as_string)
                            .ok_or_else(|| anyhow::anyhow!("missing device identifier"))?
                            .to_owned();
                        let credentials = airtoss_engine::auth::pair_prompt(&mut conn, || {
                            send(
                                &request.id,
                                &request.session_id,
                                json!({"event":"pin_required","host":peer.host}),
                            );
                            let deadline =
                                std::time::Instant::now() + std::time::Duration::from_secs(120);
                            loop {
                                child_cancel.check()?;
                                anyhow::ensure!(
                                    std::time::Instant::now() < deadline,
                                    "PIN entry timed out"
                                );
                                match rx.recv_timeout(std::time::Duration::from_millis(100)) {
                                    Ok(pin) => return Ok(pin),
                                    Err(std::sync::mpsc::RecvTimeoutError::Timeout) => {}
                                    Err(_) => anyhow::bail!("PIN entry cancelled"),
                                }
                            }
                        })?;
                        airtoss_engine::credentials::save(
                            &airtoss_engine::credentials::directory(),
                            &device_id,
                            &credentials,
                        )?;
                        send(
                            &request.id,
                            &request.session_id,
                            json!({"event":"paired","device_id":device_id}),
                        );
                        Ok(())
                    })();
                    if let Err(error) = result {
                        send(
                            &request.id,
                            &request.session_id,
                            airtoss_engine::transport::error_event(&error),
                        );
                    }
                });
                running = Some(Running {
                    id: session,
                    cancel,
                    worker: Some(worker),
                    gain: std::sync::Arc::new(std::sync::atomic::AtomicU32::new(0)),
                    fade_out: std::sync::Arc::new(std::sync::atomic::AtomicU32::new(0)),
                    extra_delay_ms: std::sync::Arc::new(std::sync::atomic::AtomicU32::new(0)),
                    mailbox: Arc::new(LatencyMailbox::default()),
                    profile: std::sync::Mutex::new("balanced".into()),
                    pending_pin: Some(tx),
                    volume: airtoss_engine::volume::Control::default(),
                });
            }
            "stop" => {
                if running.as_ref().is_some_and(|r| r.id == request.session_id) {
                    let old = running.take().unwrap();
                    drop(old);
                }
                send(&request.id, &request.session_id, json!({"event":"stopped"}));
            }
            _ => command_error(&request.id, &request.session_id, "unknown_command", "unknown command"),
        }
    }
    if let Some(old) = running {
        drop(old);
    }
}
}

#[cfg(windows)]
fn main() {
    imp::run();
}

#[cfg(not(windows))]
fn main() {}
