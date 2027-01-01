//! JNI bridge exposing airtoss-engine (NTP AirPlay 2 + ExternalPcmSource + 10-band EQ + HAP pairing)
//! to Android Kotlin (`com.airtoss.android.engine.NativeEngine`).

use airtoss_engine::{
    audio_source::{ExternalPcmHandle, ExternalPcmSource},
    auth,
    rtsp::{Cancellation, Connection},
    session::{self, StreamOptions},
    transport::error_event,
    volume,
};
use jni::{
    JNIEnv, JavaVM,
    objects::{GlobalRef, JByteArray, JClass, JFloatArray, JObject, JString, JValue},
    sys::{jfloat, jint, jlong, jstring},
};
use serde_json::{Value as Json, json};
use std::{
    collections::HashMap,
    net::{IpAddr, SocketAddr},
    panic::{AssertUnwindSafe, catch_unwind},
    sync::{
        Arc, Mutex, OnceLock,
        atomic::{AtomicI64, AtomicU32, Ordering},
        mpsc,
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

const ANDROID_LOCAL_TARGET_MS: f64 = 20.0;

struct SessionHandle {
    cancel: Cancellation,
    gain: Arc<AtomicU32>,
    volume: volume::Control,
    pcm: ExternalPcmHandle,
    worker: Mutex<Option<JoinHandle<()>>>,
}

struct PairHandle {
    cancel: Cancellation,
    pin_tx: mpsc::SyncSender<String>,
    worker: Mutex<Option<JoinHandle<()>>>,
}

static SESSIONS: OnceLock<Mutex<HashMap<i64, Arc<SessionHandle>>>> = OnceLock::new();
static PAIRS: OnceLock<Mutex<HashMap<i64, Arc<PairHandle>>>> = OnceLock::new();
static NEXT_HANDLE: AtomicI64 = AtomicI64::new(1);

fn sessions() -> &'static Mutex<HashMap<i64, Arc<SessionHandle>>> {
    SESSIONS.get_or_init(|| Mutex::new(HashMap::new()))
}

fn pairs() -> &'static Mutex<HashMap<i64, Arc<PairHandle>>> {
    PAIRS.get_or_init(|| Mutex::new(HashMap::new()))
}

fn lock_map<T>(map: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    map.lock().unwrap_or_else(|e| e.into_inner())
}

fn lock_slot<T>(slot: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    lock_map(slot)
}

fn allocate_handle() -> i64 {
    loop {
        let id = NEXT_HANDLE.fetch_add(1, Ordering::Relaxed);
        if id > 0 {
            return id;
        }
    }
}

fn take_session(handle: i64) -> Option<Arc<SessionHandle>> {
    if handle == 0 {
        return None;
    }
    lock_map(sessions()).get(&handle).cloned()
}

fn take_pair(handle: i64) -> Option<Arc<PairHandle>> {
    if handle == 0 {
        return None;
    }
    lock_map(pairs()).get(&handle).cloned()
}

fn remove_session(handle: i64) -> Option<Arc<SessionHandle>> {
    if handle == 0 {
        return None;
    }
    lock_map(sessions()).remove(&handle)
}

fn remove_pair(handle: i64) -> Option<Arc<PairHandle>> {
    if handle == 0 {
        return None;
    }
    lock_map(pairs()).remove(&handle)
}

fn join_worker_without_self_deadlock(slot: &Mutex<Option<JoinHandle<()>>>) {
    let worker = lock_slot(slot).take();
    if let Some(worker) = worker {
        if worker.thread().id() != thread::current().id() {
            let _ = worker.join();
        }
    }
}

fn panic_text(payload: Box<dyn std::any::Any + Send>) -> String {
    if let Some(s) = payload.downcast_ref::<&'static str>() {
        (*s).to_owned()
    } else if let Some(s) = payload.downcast_ref::<String>() {
        s.clone()
    } else {
        "native worker panicked".to_owned()
    }
}

fn pcm_push_params_valid(length: i32, array_len: i32, sample_rate: i32, channels: i32) -> bool {
    if length <= 0 || array_len < 0 || length > array_len {
        return false;
    }
    if !(8000..=192_000).contains(&sample_rate) || !(1..=8).contains(&channels) {
        return false;
    }
    let frame_bytes = (channels as usize) * 2;
    (length as usize) % frame_bytes == 0
}

fn decode_pcm16_le(bytes: &[u8]) -> Vec<i16> {
    bytes
        .chunks_exact(2)
        .map(|pair| i16::from_le_bytes([pair[0], pair[1]]))
        .collect()
}

fn call_callback_string(vm: &JavaVM, callback: &GlobalRef, method: &str, payload: &str) {
    if let Ok(mut env) = vm.attach_current_thread() {
        if let Ok(jstr) = env.new_string(payload) {
            let _ = env.call_method(
                callback.as_obj(),
                method,
                "(Ljava/lang/String;)V",
                &[JValue::Object(&jstr)],
            );
            if env.exception_check().unwrap_or(false) {
                let _ = env.exception_clear();
            }
        }
    }
}

fn emit_local_error(env: &mut JNIEnv, callback: &JObject, code: &str, message: &str) {
    let payload = json!({
        "event": "error",
        "code": code,
        "message": message,
        "host": Json::Null,
        "channel": "native",
        "retryable": false,
        "qualified": false,
    })
    .to_string();
    if let Ok(jstr) = env.new_string(payload) {
        let _ = env.call_method(callback, "onEvent", "(Ljava/lang/String;)V", &[JValue::Object(&jstr)]);
        if env.exception_check().unwrap_or(false) {
            let _ = env.exception_clear();
        }
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_com_airtoss_android_engine_NativeEngine_nativeVersion(
    env: JNIEnv,
    _cls: JClass,
) -> jstring {
    catch_unwind(AssertUnwindSafe(|| {
        env.new_string(env!("CARGO_PKG_VERSION"))
            .map(|s| s.into_raw())
            .unwrap_or(std::ptr::null_mut())
    }))
    .unwrap_or(std::ptr::null_mut())
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_com_airtoss_android_engine_NativeEngine_nativeStartSession(
    mut env: JNIEnv,
    _cls: JClass,
    config_json: JString,
    callback: JObject,
) -> jlong {
    let result = catch_unwind(AssertUnwindSafe(|| {
        let config_str: String = match env.get_string(&config_json) {
            Ok(s) => s.into(),
            Err(_) => return 0,
        };
        let mut options: StreamOptions = match serde_json::from_str(&config_str) {
            Ok(o) => o,
            Err(e) => {
                emit_local_error(&mut env, &callback, "invalid_config", &e.to_string());
                return 0;
            }
        };
        options.timing = "ntp".into();
        if let Err(e) = options.validate() {
            emit_local_error(&mut env, &callback, "invalid_config", &e.to_string());
            return 0;
        }

        let vm = match env.get_java_vm() {
            Ok(v) => v,
            Err(_) => return 0,
        };
        let cb_ref = match env.new_global_ref(&callback) {
            Ok(r) => r,
            Err(_) => return 0,
        };

        let initial_gain = options.gain.clamp(0.0, 1.0);
        let target_ms = ANDROID_LOCAL_TARGET_MS;
        let (source, pcm_handle) = ExternalPcmSource::new(options.sample_rate, "android-pcm");
        source.set_target_queue_ms(target_ms);
        let cancel = Cancellation::default();
        let gain = Arc::new(AtomicU32::new(initial_gain.to_bits()));
        let vol = volume::Control::default();

        let t_cancel = cancel.clone();
        let t_gain = gain.clone();
        let t_vol = vol.clone();
        let worker = thread::Builder::new()
            .name("airtoss-android-session".into())
            .spawn(move || {
                let outcome = catch_unwind(AssertUnwindSafe(|| {
                    let emit = |event: Json| {
                        call_callback_string(&vm, &cb_ref, "onEvent", &event.to_string());
                    };
                    if let Err(err) =
                        session::run_with_source(options, source, t_cancel, t_gain, t_vol, emit)
                    {
                        call_callback_string(
                            &vm,
                            &cb_ref,
                            "onEvent",
                            &error_event(&err).to_string(),
                        );
                    }
                }));
                if let Err(payload) = outcome {
                    let msg = panic_text(payload);
                    let ev = json!({
                        "event": "error",
                        "code": "worker_panic",
                        "message": msg,
                        "host": Json::Null,
                        "channel": "worker",
                        "retryable": false,
                        "qualified": false,
                    })
                    .to_string();
                    call_callback_string(&vm, &cb_ref, "onEvent", &ev);
                }
            });

        match worker {
            Ok(join_handle) => {
                let entry = Arc::new(SessionHandle {
                    cancel,
                    gain,
                    volume: vol,
                    pcm: pcm_handle,
                    worker: Mutex::new(Some(join_handle)),
                });
                let handle = allocate_handle();
                lock_map(sessions()).insert(handle, entry);
                handle
            }
            Err(e) => {
                emit_local_error(&mut env, &callback, "spawn_failed", &e.to_string());
                0
            }
        }
    }));
    result.unwrap_or(0)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_com_airtoss_android_engine_NativeEngine_nativePushPcm16(
    env: JNIEnv,
    _cls: JClass,
    handle: jlong,
    data: JByteArray,
    length: jint,
    sample_rate: jint,
    channels: jint,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if handle == 0 || length <= 0 {
            return;
        }
        let session = match take_session(handle) {
            Some(s) => s,
            None => return,
        };
        let array_len = env.get_array_length(&data).unwrap_or(0);
        if !pcm_push_params_valid(length, array_len, sample_rate, channels) {
            return;
        }
        let byte_len = length as usize;
        let mut bytes = vec![0u8; byte_len];
        let view = unsafe {
            std::slice::from_raw_parts_mut(bytes.as_mut_ptr().cast::<i8>(), bytes.len())
        };
        if env.get_byte_array_region(&data, 0, view).is_err() {
            if env.exception_check().unwrap_or(false) {
                let _ = env.exception_clear();
            }
            return;
        }
        let samples = decode_pcm16_le(&bytes);
        let _ = session
            .pcm
            .push_i16(&samples, sample_rate as u32, channels as usize);
    }));
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_com_airtoss_android_engine_NativeEngine_nativeSetVolume(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
    sequence: jlong,
    percent: jint,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if let Some(session) = take_session(handle) {
            session.volume.set(volume::Command {
                sequence: sequence.max(0) as u64,
                percent: percent.clamp(0, 100) as u8,
            });
        }
    }));
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_com_airtoss_android_engine_NativeEngine_nativeSetGain(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
    gain: jfloat,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if let Some(session) = take_session(handle) {
            let g = if gain.is_finite() {
                gain.clamp(0.0, 1.0)
            } else {
                1.0
            };
            session.gain.store(g.to_bits(), Ordering::Relaxed);
        }
    }));
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_com_airtoss_android_engine_NativeEngine_nativeSetEq(
    env: JNIEnv,
    _cls: JClass,
    handle: jlong,
    gains11: JFloatArray,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if handle == 0 {
            return;
        }
        let array_len = env.get_array_length(&gains11).unwrap_or(0);
        if array_len < 11 {
            return;
        }
        let session = match take_session(handle) {
            Some(s) => s,
            None => return,
        };
        let mut buf = [0.0f32; 11];
        if env.get_float_array_region(&gains11, 0, &mut buf).is_err() {
            if env.exception_check().unwrap_or(false) {
                let _ = env.exception_clear();
            }
            return;
        }
        session.pcm.set_eq(&buf);
    }));
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_com_airtoss_android_engine_NativeEngine_nativeStopSession(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if let Some(session) = remove_session(handle) {
            session.cancel.cancel();
            join_worker_without_self_deadlock(&session.worker);
        }
    }));
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_com_airtoss_android_engine_NativeEngine_nativeProbeInfo(
    mut env: JNIEnv,
    _cls: JClass,
    host: JString,
    port: jint,
) -> jstring {
    let result = catch_unwind(AssertUnwindSafe(|| {
        let host_str: String = match env.get_string(&host) {
            Ok(s) => s.into(),
            Err(_) => return std::ptr::null_mut(),
        };
        let ip: IpAddr = match host_str.parse() {
            Ok(ip) => ip,
            Err(e) => {
                let err = json!({"error": e.to_string()}).to_string();
                return env.new_string(err).map(|s| s.into_raw()).unwrap_or(std::ptr::null_mut());
            }
        };
        let port_u16 = port.clamp(1, 65535) as u16;
        let out = match session::probe_info(ip, port_u16, Cancellation::default()) {
            Ok(info) => info.to_string(),
            Err(e) => json!({"error": e.to_string()}).to_string(),
        };
        env.new_string(out)
            .map(|s| s.into_raw())
            .unwrap_or(std::ptr::null_mut())
    }));
    result.unwrap_or(std::ptr::null_mut())
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_com_airtoss_android_engine_NativeEngine_nativePairStart(
    mut env: JNIEnv,
    _cls: JClass,
    host: JString,
    port: jint,
    callback: JObject,
) -> jlong {
    let result = catch_unwind(AssertUnwindSafe(|| {
        let host_str: String = match env.get_string(&host) {
            Ok(s) => s.into(),
            Err(_) => return 0,
        };
        let ip: IpAddr = match host_str.parse() {
            Ok(ip) => ip,
            Err(e) => {
                emit_local_error(&mut env, &callback, "invalid_host", &e.to_string());
                return 0;
            }
        };
        let port_u16 = port.clamp(1, 65535) as u16;
        let vm = match env.get_java_vm() {
            Ok(v) => v,
            Err(_) => return 0,
        };
        let cb_ref = match env.new_global_ref(&callback) {
            Ok(r) => r,
            Err(_) => return 0,
        };

        let cancel = Cancellation::default();
        let (pin_tx, pin_rx) = mpsc::sync_channel::<String>(1);
        let t_cancel = cancel.clone();

        let worker = thread::Builder::new()
            .name("airtoss-android-pair".into())
            .spawn(move || {
                let outcome = catch_unwind(AssertUnwindSafe(|| {
                    let emit = |val: Json| {
                        call_callback_string(&vm, &cb_ref, "onEvent", &val.to_string());
                    };
                    let result = (|| -> anyhow::Result<Json> {
                        let mut conn = Connection::connect(
                            SocketAddr::new(ip, port_u16),
                            t_cancel.clone(),
                        )?;
                        let info = conn.request("GET", "/info", &[], &[])?.plist()?;
                        let device_id = info
                            .as_dictionary()
                            .and_then(|d| d.get("deviceID"))
                            .and_then(plist::Value::as_string)
                            .unwrap_or("")
                            .to_string();
                        let creds = auth::pair_prompt(&mut conn, || {
                            emit(json!({"event":"pin_required","host":ip,"device_id":device_id}));
                            let deadline = Instant::now() + Duration::from_secs(120);
                            loop {
                                if t_cancel.is_cancelled() {
                                    return Err(airtoss_engine::rtsp::WireError::Cancelled.into());
                                }
                                match pin_rx.recv_timeout(Duration::from_millis(200)) {
                                    Ok(pin) => return Ok(pin),
                                    Err(mpsc::RecvTimeoutError::Timeout) => {
                                        if Instant::now() >= deadline {
                                            anyhow::bail!("PIN entry timed out");
                                        }
                                    }
                                    Err(mpsc::RecvTimeoutError::Disconnected) => {
                                        return Err(airtoss_engine::rtsp::WireError::Cancelled.into());
                                    }
                                }
                            }
                        })?;
                        Ok(json!({
                            "event": "paired",
                            "device_id": device_id,
                            "credentials": creds,
                        }))
                    })();
                    match result {
                        Ok(ok) => emit(ok),
                        Err(err) => emit(error_event(&err)),
                    }
                }));
                if let Err(payload) = outcome {
                    let ev = json!({
                        "event": "error",
                        "code": "pair_panic",
                        "message": panic_text(payload),
                        "host": ip.to_string(),
                        "channel": "pair",
                        "retryable": false,
                        "qualified": false,
                    })
                    .to_string();
                    call_callback_string(&vm, &cb_ref, "onEvent", &ev);
                }
            });

        match worker {
            Ok(join_handle) => {
                let entry = Arc::new(PairHandle {
                    cancel,
                    pin_tx,
                    worker: Mutex::new(Some(join_handle)),
                });
                let handle = allocate_handle();
                lock_map(pairs()).insert(handle, entry);
                handle
            }
            Err(e) => {
                emit_local_error(&mut env, &callback, "spawn_failed", &e.to_string());
                0
            }
        }
    }));
    result.unwrap_or(0)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_com_airtoss_android_engine_NativeEngine_nativePairSubmitPin(
    mut env: JNIEnv,
    _cls: JClass,
    pair_handle: jlong,
    pin: JString,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if pair_handle == 0 {
            return;
        }
        if let Some(handle) = take_pair(pair_handle) {
            if let Ok(text) = env.get_string(&pin) {
                let pin_str: String = text.into();
                let _ = handle.pin_tx.try_send(pin_str);
            }
        }
    }));
}


#[unsafe(no_mangle)]
pub extern "system" fn Java_com_airtoss_android_engine_NativeEngine_nativePairCancel(
    _env: JNIEnv,
    _cls: JClass,
    pair_handle: jlong,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if let Some(handle) = remove_pair(pair_handle) {
            handle.cancel.cancel();
            join_worker_without_self_deadlock(&handle.worker);
        }
    }));
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pcm_push_params_valid_rejects_bad_shapes() {
        assert!(pcm_push_params_valid(4, 4, 48000, 2));
        assert!(pcm_push_params_valid(2, 8, 8000, 1));
        assert!(pcm_push_params_valid(16, 16, 192000, 8));

        assert!(!pcm_push_params_valid(0, 16, 48000, 2));
        assert!(!pcm_push_params_valid(-2, 16, 48000, 2));
        assert!(!pcm_push_params_valid(8, 4, 48000, 2));
        assert!(!pcm_push_params_valid(3, 16, 48000, 1), "odd byte count");
        assert!(!pcm_push_params_valid(6, 16, 48000, 2), "non-integer stereo frame");
        assert!(!pcm_push_params_valid(4, 16, 48000, 0));
        assert!(!pcm_push_params_valid(4, 16, 48000, 9));
        assert!(!pcm_push_params_valid(4, 16, 7999, 2));
        assert!(!pcm_push_params_valid(4, 16, 192001, 2));
    }

    #[test]
    fn decode_pcm16_le_exact_and_chunked_safe() {
        assert!(decode_pcm16_le(&[]).is_empty());
        assert!(decode_pcm16_le(&[0x7f]).is_empty());
        let bytes = [0x01, 0x00, 0xff, 0x7f, 0x00, 0x80, 0xfe, 0xff, 0x7f];
        assert_eq!(decode_pcm16_le(&bytes), vec![1, 32767, -32768, -2]);
        assert_eq!(decode_pcm16_le(&bytes[..8]).len(), 4);
    }

    #[test]
    fn self_join_guard_avoids_deadlock_and_external_join_is_idempotent() {
        let slot = Arc::new(Mutex::new(None::<JoinHandle<()>>));
        let (start_tx, start_rx) = mpsc::channel::<()>();
        let (done_tx, done_rx) = mpsc::channel::<()>();
        let slot_for_worker = slot.clone();
        let w = thread::spawn(move || {
            start_rx.recv().unwrap();
            join_worker_without_self_deadlock(&slot_for_worker);
            done_tx.send(()).unwrap();
        });
        *lock_slot(&slot) = Some(w);
        start_tx.send(()).unwrap();
        assert!(done_rx.recv_timeout(Duration::from_secs(2)).is_ok());

        let external = thread::spawn(|| {});
        let ext_slot = Mutex::new(Some(external));
        join_worker_without_self_deadlock(&ext_slot);
        join_worker_without_self_deadlock(&ext_slot);
        assert!(lock_slot(&ext_slot).is_none());
    }
}
