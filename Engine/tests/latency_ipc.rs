#![cfg(windows)]

use serde_json::{Value, json};
use std::{
    io::{BufRead, BufReader, Write},
    process::{Child, ChildStdin, ChildStdout, Command, Stdio},
    sync::mpsc::{self, Receiver},
    time::{Duration, Instant},
};

struct EngineProc {
    child: Child,
    stdin: ChildStdin,
    rx: Receiver<Value>,
}

impl EngineProc {
    fn spawn() -> Self {
        let mut child = Command::new(env!("CARGO_BIN_EXE_airtoss-engine"))
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .expect("spawn airtoss-engine");
        let stdin = child.stdin.take().unwrap();
        let stdout: ChildStdout = child.stdout.take().unwrap();
        let (tx, rx) = mpsc::channel();
        std::thread::spawn(move || {
            let reader = BufReader::new(stdout);
            for line in reader.lines() {
                match line {
                    Ok(text) => {
                        if let Ok(v) = serde_json::from_str::<Value>(&text) {
                            if tx.send(v).is_err() {
                                break;
                            }
                        }
                    }
                    Err(_) => break,
                }
            }
        });
        Self { child, stdin, rx }
    }

    fn send(&mut self, id: &str, session: &str, command: &str, params: Value) {
        let line = json!({
            "version": 1,
            "id": id,
            "session_id": session,
            "command": command,
            "params": params,
        })
        .to_string();
        writeln!(self.stdin, "{line}").unwrap();
        self.stdin.flush().unwrap();
    }

    fn wait_for(&self, pred: impl Fn(&Value) -> bool, timeout: Duration) -> Value {
        let deadline = Instant::now() + timeout;
        while Instant::now() < deadline {
            let left = deadline.saturating_duration_since(Instant::now());
            match self.rx.recv_timeout(left.min(Duration::from_millis(200))) {
                Ok(v) => {
                    if pred(&v) {
                        return v;
                    }
                }
                Err(mpsc::RecvTimeoutError::Timeout) => continue,
                Err(mpsc::RecvTimeoutError::Disconnected) => panic!("engine stdout closed unexpectedly"),
            }
        }
        panic!("timed out waiting for matching engine IPC event");
    }
}

impl Drop for EngineProc {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

#[test]
fn hello_advertises_capabilities_and_delay_command_errors_are_command_scoped() {
    let mut engine = EngineProc::spawn();
    engine.send("h1", "s-test", "hello", json!({}));
    let hello = engine.wait_for(|v| v["event"] == "hello", Duration::from_secs(5));
    assert_eq!(hello["id"], "h1");
    assert_eq!(hello["latency_transition_version"], 2);
    assert_eq!(hello["max_extra_ms"], 2000);
    assert_eq!(hello["supports_preroll"], true);
    assert_eq!(hello["supports_progress"], true);
    assert!(hello["commands"].as_array().unwrap().iter().any(|c| c == "set_latency"));
    let algorithms: Vec<&str> = hello["algorithms"]
        .as_array()
        .unwrap()
        .iter()
        .filter_map(|v| v.as_str())
        .collect();
    assert!(algorithms.contains(&"time_stretch") && algorithms.contains(&"silence"));

    engine.send("d1", "s-test", "set_latency", json!({"extra_ms": 500}));
    let err = engine.wait_for(|v| v["id"] == "d1" && v["event"] == "error", Duration::from_secs(5));
    assert_eq!(err["code"], "no_active_stream");
    assert_eq!(err["command_error"], true);

    engine.send("d2", "s-test", "set_latency", json!({"extra_ms": 2500}));
    let err2 = engine.wait_for(|v| v["id"] == "d2" && v["event"] == "error", Duration::from_secs(5));
    assert_eq!(err2["code"], "no_active_stream");

    engine.send("u1", "s-test", "nonexistent_cmd", json!({}));
    let unknown = engine.wait_for(|v| v["id"] == "u1", Duration::from_secs(5));
    assert_eq!(unknown["event"], "error");
    assert_eq!(unknown["code"], "unknown_command");
    assert_eq!(unknown["command_error"], true);

    engine.send("h2", "s-test", "hello", json!({}));
    let still_alive = engine.wait_for(|v| v["id"] == "h2" && v["event"] == "hello", Duration::from_secs(5));
    assert_eq!(still_alive["latency_transition_version"], 2);
}

#[test]
fn invalid_start_delay_fields_fail_cleanly_without_crashing_engine() {
    let mut engine = EngineProc::spawn();
    engine.send(
        "b1",
        "s-invalid",
        "start",
        json!({
            "peers": [{"host": "127.0.0.1", "port": 65500, "codecs": [2]}],
            "latency_ms": 120,
            "gain": 0.5,
            "initial_extra_ms": 2500
        }),
    );
    let err = engine.wait_for(|v| v["id"] == "b1" && v["event"] == "error", Duration::from_secs(5));
    assert_eq!(err["code"], "command_error");

    engine.send(
        "b2",
        "s-invalid",
        "start",
        json!({
            "peers": [{"host": "127.0.0.1", "port": 65500, "codecs": [2]}],
            "latency_ms": 120,
            "gain": 0.5,
            "latency_profile": "invalid-mode"
        }),
    );
    let err2 = engine.wait_for(|v| v["id"] == "b2" && v["event"] == "error", Duration::from_secs(5));
    assert!(err2["event"] == "error");

    engine.send("h3", "s-invalid", "hello", json!({}));
    engine.wait_for(|v| v["id"] == "h3" && v["event"] == "hello", Duration::from_secs(5));
}
