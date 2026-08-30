use async_trait::async_trait;
use std::collections::BTreeMap;
use std::env;
use std::ffi::OsString;
use std::fs;
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::Arc;
use std::time::Duration;
use tempfile::TempDir;
use tokio_util::sync::CancellationToken;
use v8_ci::config::{RedactionSet, SecretString};
use v8_ci::process::{
    ProcessError, ProcessOutput, ProcessPort, ProcessRequest, ProcessSensitivity, ProcessStatus,
    SystemProcessPort,
};

const HELPER_MODE: &str = "V8_CI_PROCESS_HELPER";
const HELPER_ARGS: &str = "V8_CI_PROCESS_HELPER_ARGS";
const TREE_PID_FILE: &str = "V8_CI_TREE_PID_FILE";
const HOST_ONLY: &str = "V8_CI_HOST_ONLY_SENTINEL";

fn main() {
    if let Some(mode) = env::var_os(HELPER_MODE) {
        if matches!(
            mode.to_string_lossy().as_ref(),
            "live-driver"
                | "live-redaction-driver"
                | "live-sensitive-driver"
                | "live-heartbeat-driver"
        ) {
            live_driver(&mode.to_string_lossy());
            return;
        }
        helper(&mode.to_string_lossy());
        return;
    }

    // SAFETY: this standalone test binary has not started its runtime or any threads yet.
    unsafe { env::set_var(HOST_ONLY, "must-not-leak") };
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .expect("test runtime must build");
    runtime.block_on(async {
        argv_env_and_streams_round_trip_without_shell().await;
        split_and_overlapping_secrets_are_redacted_on_both_streams().await;
        truncated_secret_prefix_is_never_returned().await;
        large_output_is_bounded_without_pipe_deadlock().await;
        timeout_terminates_owned_process_tree().await;
        cancellation_terminates_owned_process_tree().await;
        dropping_run_future_terminates_owned_process_tree().await;
        cancellation_wins_when_already_ready_with_timeout().await;
        invalid_inputs_return_typed_errors().await;
        sensitive_diagnostics_hide_arguments_and_environment().await;
        normal_process_output_can_be_streamed_live().await;
        live_process_output_is_redacted_and_sensitive_output_is_suppressed().await;
        live_process_output_reports_a_running_process().await;
        object_safe_port_works_behind_arc().await;
        eprintln!("process integration scenarios: 13 passed");
    });
}

fn live_driver(mode: &str) {
    let temp = TempDir::new().expect("temp directory must exist");
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .expect("test runtime must build");
    runtime.block_on(async {
        let mut request = helper_request(
            if mode == "live-driver" {
                "echo"
            } else if mode == "live-heartbeat-driver" {
                "slow"
            } else {
                "redact"
            },
            temp.path(),
        );
        let redactions = RedactionSet::from_secrets([SecretString::new("token-secret")]);
        request.sensitivity = if mode == "live-sensitive-driver" {
            ProcessSensitivity::sensitive(redactions)
        } else {
            ProcessSensitivity::normal(redactions)
        };
        SystemProcessPort::live()
            .run(request, CancellationToken::new())
            .await
            .expect("live helper must run");
    });
}

fn helper(mode: &str) {
    match mode {
        "echo" => {
            for value in env::args_os().skip(1) {
                println!("arg={}", value.to_string_lossy());
            }
            println!(
                "explicit={}",
                env::var(HELPER_ARGS).unwrap_or_else(|_| "<missing>".to_owned())
            );
            println!("host_present={}", env::var_os(HOST_ONLY).is_some());
            eprintln!("stderr-ok");
        }
        "slow" => {
            std::thread::sleep(Duration::from_millis(700));
            eprintln!("slow-done");
        }
        "redact" => {
            write_split(io::stdout(), b"prefix token-", b"secret token suffix\n");
            write_split(io::stderr(), b"prefix token-", b"secret token suffix\n");
        }
        "large" => {
            let stdout = std::thread::spawn(|| write_repeated(io::stdout(), b'o'));
            let stderr = std::thread::spawn(|| write_repeated(io::stderr(), b'e'));
            stdout.join().expect("stdout writer must finish");
            stderr.join().expect("stderr writer must finish");
        }
        "truncated-secret" => {
            let fill = vec![b'x'; SystemProcessPort::OUTPUT_LIMIT - "token-".len()];
            let mut stdout = io::stdout();
            stdout.write_all(&fill).expect("prefix fill must write");
            stdout
                .write_all(b"token-secret")
                .expect("truncated secret must write");
        }
        "tree-parent" => {
            let pid_file = env::var_os(TREE_PID_FILE).expect("tree pid file is required");
            let executable = env::current_exe().expect("test executable path is required");
            let mut child = Command::new(executable)
                .env(HELPER_MODE, "tree-child")
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .spawn()
                .expect("tree child must spawn");
            fs::write(pid_file, child.id().to_string()).expect("tree pid must be written");
            let _ = child.wait();
        }
        "tree-child" => loop {
            std::thread::sleep(Duration::from_secs(60));
        },
        other => panic!("unknown helper mode: {other}"),
    }
}

fn write_split(mut writer: impl Write, first: &[u8], second: &[u8]) {
    writer.write_all(first).expect("first half must write");
    writer.flush().expect("first half must flush");
    std::thread::sleep(Duration::from_millis(20));
    writer.write_all(second).expect("second half must write");
    writer.flush().expect("second half must flush");
}

fn write_repeated(mut writer: impl Write, byte: u8) {
    let block = vec![byte; 64 * 1024];
    for _ in 0..32 {
        writer.write_all(&block).expect("large output must write");
    }
}

fn helper_request(mode: &str, cwd: &Path) -> ProcessRequest {
    let mut env = BTreeMap::new();
    env.insert(OsString::from(HELPER_MODE), OsString::from(mode));
    ProcessRequest {
        executable: env::current_exe().expect("test executable path is required"),
        args: Vec::new(),
        cwd: cwd.to_owned(),
        env,
        timeout: Duration::from_secs(5),
        sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
    }
}

async fn argv_env_and_streams_round_trip_without_shell() {
    let temp = TempDir::new().expect("temp directory must exist");
    let mut request = helper_request("echo", temp.path());
    request.args = ["space value", "&|$()", "quote\"value"]
        .into_iter()
        .map(OsString::from)
        .collect();
    request.env.insert(
        OsString::from(HELPER_ARGS),
        OsString::from("explicit value"),
    );

    let output = SystemProcessPort::new()
        .run(request, CancellationToken::new())
        .await
        .expect("helper must run");

    assert_eq!(output.status, ProcessStatus::Exited(0));
    assert_eq!(
        output.stdout.text,
        "arg=space value\narg=&|$()\narg=quote\"value\nexplicit=explicit value\nhost_present=false\n"
    );
    assert_eq!(output.stderr.text, "stderr-ok\n");
    assert!(!output.stdout.truncated);
    assert!(!output.stderr.truncated);
}

async fn split_and_overlapping_secrets_are_redacted_on_both_streams() {
    let temp = TempDir::new().expect("temp directory must exist");
    let redactions = RedactionSet::from_secrets([
        SecretString::new("token"),
        SecretString::new("token-secret"),
    ]);
    let mut request = helper_request("redact", temp.path());
    request.sensitivity = ProcessSensitivity::normal(redactions);

    let output = SystemProcessPort::new()
        .run(request, CancellationToken::new())
        .await
        .expect("helper must run");

    assert_eq!(output.stdout.text, "prefix [REDACTED] [REDACTED] suffix\n");
    assert_eq!(output.stderr.text, "prefix [REDACTED] [REDACTED] suffix\n");
    for stream in [&output.stdout.text, &output.stderr.text] {
        assert!(!stream.contains("token"));
        assert!(!stream.contains("secret"));
    }
}

async fn large_output_is_bounded_without_pipe_deadlock() {
    let temp = TempDir::new().expect("temp directory must exist");
    let output = SystemProcessPort::new()
        .run(
            helper_request("large", temp.path()),
            CancellationToken::new(),
        )
        .await
        .expect("large helper must terminate");

    assert_eq!(output.status, ProcessStatus::Exited(0));
    assert!(output.stdout.truncated);
    assert!(output.stderr.truncated);
    assert_eq!(output.stdout.text.len(), SystemProcessPort::OUTPUT_LIMIT);
    assert_eq!(output.stderr.text.len(), SystemProcessPort::OUTPUT_LIMIT);
}

async fn truncated_secret_prefix_is_never_returned() {
    let temp = TempDir::new().expect("temp directory must exist");
    let redactions = RedactionSet::from_secrets([SecretString::new("token-secret")]);
    let mut request = helper_request("truncated-secret", temp.path());
    request.sensitivity = ProcessSensitivity::normal(redactions);

    let output = SystemProcessPort::new()
        .run(request, CancellationToken::new())
        .await
        .expect("truncated-secret helper must terminate");

    assert!(output.stdout.truncated);
    assert!(!output.stdout.text.contains("token-"));
    assert!(output.stdout.text.ends_with("[REDACTED]"));
}

async fn timeout_terminates_owned_process_tree() {
    let temp = TempDir::new().expect("temp directory must exist");
    let pid_file = temp.path().join("timeout-child.pid");
    let mut request = tree_request(temp.path(), &pid_file);
    request.timeout = Duration::from_millis(150);

    let result = SystemProcessPort::new()
        .run(request, CancellationToken::new())
        .await;

    assert!(matches!(result, Err(ProcessError::Timeout)));
    let pid = read_pid(&pid_file).await;
    assert_eventually_dead(pid).await;
}

async fn cancellation_terminates_owned_process_tree() {
    let temp = TempDir::new().expect("temp directory must exist");
    let pid_file = temp.path().join("cancel-child.pid");
    let request = tree_request(temp.path(), &pid_file);
    let cancellation = CancellationToken::new();
    let port = SystemProcessPort::new();
    let child_cancellation = cancellation.clone();
    let running = tokio::spawn(async move { port.run(request, child_cancellation).await });

    let pid = read_pid(&pid_file).await;
    cancellation.cancel();
    let result = running.await.expect("process future must join");

    assert!(matches!(result, Err(ProcessError::Cancelled)));
    assert_eventually_dead(pid).await;
}

async fn dropping_run_future_terminates_owned_process_tree() {
    let temp = TempDir::new().expect("temp directory must exist");
    let pid_file = temp.path().join("drop-child.pid");
    let request = tree_request(temp.path(), &pid_file);
    let port = SystemProcessPort::new();
    let mut running = Box::pin(port.run(request, CancellationToken::new()));
    let pid = tokio::select! {
        result = &mut running => panic!("tree helper exited early: {result:?}"),
        pid = read_pid(&pid_file) => pid,
    };

    drop(running);

    assert_eventually_dead(pid).await;
}

fn tree_request(cwd: &Path, pid_file: &Path) -> ProcessRequest {
    let mut request = helper_request("tree-parent", cwd);
    request.env.insert(
        OsString::from(TREE_PID_FILE),
        pid_file.as_os_str().to_owned(),
    );
    request
}

async fn read_pid(path: &Path) -> u32 {
    for _ in 0..100 {
        if let Ok(text) = fs::read_to_string(path) {
            return text.trim().parse().expect("pid file must contain a pid");
        }
        tokio::time::sleep(Duration::from_millis(10)).await;
    }
    panic!("child pid file was not written");
}

async fn assert_eventually_dead(pid: u32) {
    for _ in 0..100 {
        if !process_is_alive(pid) {
            return;
        }
        tokio::time::sleep(Duration::from_millis(10)).await;
    }
    panic!("owned child process {pid} survived termination");
}

#[cfg(windows)]
fn process_is_alive(pid: u32) -> bool {
    use windows_sys::Win32::Foundation::{CloseHandle, WAIT_TIMEOUT};
    use windows_sys::Win32::System::Threading::{
        OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, WaitForSingleObject,
    };

    const SYNCHRONIZE_ACCESS: u32 = 0x0010_0000;

    unsafe {
        let handle = OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE_ACCESS,
            0,
            pid,
        );
        if handle.is_null() {
            return false;
        }
        let result = WaitForSingleObject(handle, 0) == WAIT_TIMEOUT;
        CloseHandle(handle);
        result
    }
}

#[cfg(unix)]
fn process_is_alive(pid: u32) -> bool {
    unsafe { libc::kill(pid as i32, 0) == 0 }
}

async fn cancellation_wins_when_already_ready_with_timeout() {
    let temp = TempDir::new().expect("temp directory must exist");
    let cancellation = CancellationToken::new();
    cancellation.cancel();
    let mut request = helper_request("echo", temp.path());
    request.timeout = Duration::ZERO;

    let result = SystemProcessPort::new().run(request, cancellation).await;

    assert!(matches!(result, Err(ProcessError::Cancelled)));
}

async fn invalid_inputs_return_typed_errors() {
    let temp = TempDir::new().expect("temp directory must exist");
    let mut relative_cwd = helper_request("echo", temp.path());
    relative_cwd.cwd = PathBuf::from("relative");
    assert!(matches!(
        SystemProcessPort::new()
            .run(relative_cwd, CancellationToken::new())
            .await,
        Err(ProcessError::InvalidWorkingDirectory)
    ));

    let mut relative_executable = helper_request("echo", temp.path());
    relative_executable.executable = PathBuf::from("helper");
    assert!(matches!(
        SystemProcessPort::new()
            .run(relative_executable, CancellationToken::new())
            .await,
        Err(ProcessError::InvalidExecutable)
    ));

    let mut missing_executable = helper_request("echo", temp.path());
    missing_executable.executable = temp.path().join("missing-helper.exe");
    assert!(matches!(
        SystemProcessPort::new()
            .run(missing_executable, CancellationToken::new())
            .await,
        Err(ProcessError::Spawn { .. })
    ));
}

async fn sensitive_diagnostics_hide_arguments_and_environment() {
    let temp = TempDir::new().expect("temp directory must exist");
    let secret = "diagnostic-secret";
    let redactions = RedactionSet::from_secrets([SecretString::new(secret)]);
    let mut request = helper_request("echo", temp.path());
    request.args.push(OsString::from(secret));
    request
        .env
        .insert(OsString::from("SECRET"), OsString::from(secret));
    request.sensitivity = ProcessSensitivity::sensitive(redactions);
    let debug = format!("{request:?}");
    assert!(!debug.contains(secret));
    assert!(!debug.contains("SECRET"));

    request.executable = temp.path().join(secret).join("missing.exe");
    let error = SystemProcessPort::new()
        .run(request, CancellationToken::new())
        .await
        .expect_err("missing helper must fail");
    assert!(!format!("{error:?}").contains(secret));
    assert!(!error.to_string().contains(secret));
}

async fn normal_process_output_can_be_streamed_live() {
    let output = Command::new(env::current_exe().expect("test executable path is required"))
        .env(HELPER_MODE, "live-driver")
        .output()
        .expect("live driver must run");

    assert!(output.status.success());
    let stdout = String::from_utf8_lossy(&output.stdout);
    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(stdout.is_empty(), "stdout: {stdout}");
    assert!(stderr.contains("host_present=false"), "stderr: {stderr}");
    assert!(stderr.contains("stderr-ok"), "stderr: {stderr}");
}

async fn live_process_output_is_redacted_and_sensitive_output_is_suppressed() {
    let executable = env::current_exe().expect("test executable path is required");
    let redacted = Command::new(&executable)
        .env(HELPER_MODE, "live-redaction-driver")
        .output()
        .expect("redaction driver must run");
    let redacted_output = [redacted.stdout, redacted.stderr].concat();
    let redacted_output = String::from_utf8_lossy(&redacted_output);
    assert!(redacted_output.contains("[REDACTED]"));
    assert!(!redacted_output.contains("token-secret"));

    let sensitive = Command::new(executable)
        .env(HELPER_MODE, "live-sensitive-driver")
        .output()
        .expect("sensitive driver must run");
    assert!(sensitive.stdout.is_empty());
    assert!(sensitive.stderr.is_empty());
}

async fn live_process_output_reports_a_running_process() {
    let output = Command::new(env::current_exe().expect("test executable path is required"))
        .env(HELPER_MODE, "live-heartbeat-driver")
        .output()
        .expect("heartbeat driver must run");
    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(stderr.contains("process started"), "stderr: {stderr}");
    assert!(stderr.contains("process finished"), "stderr: {stderr}");
}

struct RecordingPort;

#[async_trait]
impl ProcessPort for RecordingPort {
    async fn run(
        &self,
        _request: ProcessRequest,
        _cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        Ok(ProcessOutput::exited(0))
    }
}

async fn object_safe_port_works_behind_arc() {
    let temp = TempDir::new().expect("temp directory must exist");
    let port: Arc<dyn ProcessPort> = Arc::new(RecordingPort);
    let output = port
        .run(
            helper_request("echo", temp.path()),
            CancellationToken::new(),
        )
        .await
        .expect("recording port must return output");
    assert_eq!(output.status, ProcessStatus::Exited(0));
}
