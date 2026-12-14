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
    ProcessError, ProcessLogContext, ProcessOutput, ProcessPort, ProcessRequest,
    ProcessSensitivity, ProcessStatus, SystemProcessPort,
};
use v8_ci::stage_log::StageLogWriter;

const HELPER_MODE: &str = "V8_CI_PROCESS_HELPER";
const HELPER_ARGS: &str = "V8_CI_PROCESS_HELPER_ARGS";
const TREE_PID_FILE: &str = "V8_CI_TREE_PID_FILE";
const HOST_ONLY: &str = "V8_CI_HOST_ONLY_SENTINEL";

fn main() {
    if let Some(mode) = env::var_os(HELPER_MODE) {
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
        large_output_is_complete_in_the_stage_log().await;
        timeout_drains_output_into_the_stage_log().await;
        cancellation_drains_output_into_the_stage_log().await;
        command_context_secret_is_redacted_in_both_streams().await;
        timeout_terminates_owned_process_tree().await;
        cancellation_terminates_owned_process_tree().await;
        critical_process_finishes_after_cancellation().await;
        dropping_run_future_terminates_owned_process_tree().await;
        cancellation_wins_when_already_ready_with_timeout().await;
        invalid_inputs_return_typed_errors().await;
        sensitive_diagnostics_hide_arguments_and_environment().await;
        trusted_windows_environment_overrides_request_values().await;
        object_safe_port_works_behind_arc().await;
        eprintln!("process integration scenarios: 17 passed");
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
        "redact" => {
            write_split(io::stdout(), b"prefix token-", b"secret token suffix\n");
            write_split(io::stderr(), b"prefix token-", b"secret token suffix\n");
        }
        "large" => {
            println!("stdout-first-marker");
            eprintln!("stderr-first-marker");
            let stdout = std::thread::spawn(|| write_repeated(io::stdout(), b'o'));
            let stderr = std::thread::spawn(|| write_repeated(io::stderr(), b'e'));
            stdout.join().expect("stdout writer must finish");
            stderr.join().expect("stderr writer must finish");
            println!("stdout-last-marker");
            eprintln!("stderr-last-marker");
        }
        "hang-output" => {
            println!("before-timeout-marker");
            io::stdout().flush().unwrap();
            std::thread::sleep(Duration::from_secs(60));
        }
        "critical-write" => {
            fs::write("ready", b"").unwrap();
            while !Path::new("finish").is_file() {
                std::thread::sleep(Duration::from_millis(10));
            }
            println!("critical write finished");
        }
        "truncated-secret" => {
            let fill = vec![b'x'; SystemProcessPort::OUTPUT_LIMIT - "token-".len()];
            let mut stdout = io::stdout();
            stdout.write_all(&fill).expect("prefix fill must write");
            stdout
                .write_all(b"token-secret")
                .expect("truncated secret must write");
        }
        "platform-env" => {
            println!(
                "system_root={}",
                env::var("SystemRoot").unwrap_or_else(|_| "<missing>".into())
            );
            println!(
                "comspec={}",
                env::var("ComSpec").unwrap_or_else(|_| "<missing>".into())
            );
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
        log: None,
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

async fn critical_process_finishes_after_cancellation() {
    let temp = TempDir::new().unwrap();
    let mut request = helper_request("critical-write", temp.path());
    request.timeout = Duration::MAX;
    let cancellation = CancellationToken::new();
    let child_token = cancellation.clone();
    let running = tokio::spawn(async move { SystemProcessPort::new().run(request, child_token).await });
    tokio::time::timeout(Duration::from_secs(5), async {
        while !temp.path().join("ready").is_file() {
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
    }).await.unwrap();
    cancellation.cancel();
    fs::write(temp.path().join("finish"), b"").unwrap();
    let result = tokio::time::timeout(Duration::from_secs(5), running).await.unwrap().unwrap().unwrap();
    assert_eq!(result.status, ProcessStatus::Exited(0));
    assert!(result.stdout.text.contains("critical write finished"));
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

async fn large_output_is_complete_in_the_stage_log() {
    let temp = TempDir::new().expect("temp directory must exist");
    let path = temp.path().join("large.log");
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    let mut request = helper_request("large", temp.path());
    request.log = Some(ProcessLogContext {
        stage_id: "test.stage".to_owned(),
        process_id: "large-helper".to_owned(),
        command: "process-helper large".to_owned(),
        stage: writer.handle(),
        redactions: RedactionSet::default(),
    });
    let output = SystemProcessPort::new()
        .run(request, CancellationToken::new())
        .await
        .expect("large helper must terminate");
    writer.finish("succeeded").await.unwrap();
    let log = fs::read_to_string(path).unwrap();
    assert!(output.stdout.truncated && output.stderr.truncated);
    assert!(log.contains("stdout-first-marker"));
    assert!(log.contains("stdout-last-marker"));
    assert!(log.contains("stderr-first-marker"));
    assert!(log.contains("stderr-last-marker"));
    assert!(log.len() > 2 * SystemProcessPort::OUTPUT_LIMIT);
}

async fn timeout_drains_output_into_the_stage_log() {
    let temp = TempDir::new().expect("temp directory must exist");
    let path = temp.path().join("timeout.log");
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    let mut request = helper_request("hang-output", temp.path());
    request.timeout = Duration::from_millis(150);
    request.log = Some(ProcessLogContext {
        stage_id: "test.stage".to_owned(),
        process_id: "timeout-helper".to_owned(),
        command: "process-helper hang-output".to_owned(),
        stage: writer.handle(),
        redactions: RedactionSet::default(),
    });
    let result = SystemProcessPort::new()
        .run(request, CancellationToken::new())
        .await;
    assert!(matches!(result, Err(ProcessError::Timeout)));
    writer.finish("failed").await.unwrap();
    let log = fs::read_to_string(path).unwrap();
    assert!(log.contains("before-timeout-marker"));
    assert!(log.contains("таймаут"));
}

async fn cancellation_drains_output_into_the_stage_log() {
    let temp = TempDir::new().expect("temp directory must exist");
    let path = temp.path().join("cancel.log");
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    let mut request = helper_request("hang-output", temp.path());
    request.log = Some(ProcessLogContext {
        stage_id: "test.stage".to_owned(),
        process_id: "cancel-helper".to_owned(),
        command: "process-helper hang-output".to_owned(),
        stage: writer.handle(),
        redactions: RedactionSet::default(),
    });
    let cancellation = CancellationToken::new();
    let child_cancellation = cancellation.clone();
    let running = tokio::spawn(async move {
        SystemProcessPort::new()
            .run(request, child_cancellation)
            .await
    });
    tokio::time::sleep(Duration::from_millis(100)).await;
    cancellation.cancel();
    assert!(matches!(
        running.await.unwrap(),
        Err(ProcessError::Cancelled)
    ));
    writer.finish("cancelled").await.unwrap();
    let log = fs::read_to_string(path).unwrap();
    assert!(log.contains("before-timeout-marker"));
    assert!(log.contains("результат=отменено"));
}

async fn command_context_secret_is_redacted_in_both_streams() {
    let temp = TempDir::new().expect("temp directory must exist");
    let path = temp.path().join("secret.log");
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    let mut request = helper_request("redact", temp.path());
    request.log = Some(ProcessLogContext {
        stage_id: "test.stage".to_owned(),
        process_id: "secret-helper".to_owned(),
        command: "process-helper redact token-secret".to_owned(),
        stage: writer.handle(),
        redactions: RedactionSet::from_secrets([SecretString::new("token-secret")]),
    });
    SystemProcessPort::new()
        .run(request, CancellationToken::new())
        .await
        .unwrap();
    writer.finish("succeeded").await.unwrap();
    let log = fs::read_to_string(path).unwrap();
    assert!(!log.contains("token-secret"));
    assert!(log.matches("[REDACTED]").count() >= 3);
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

async fn trusted_windows_environment_overrides_request_values() {
    #[cfg(windows)]
    {
        let temp = TempDir::new().expect("temp directory must exist");
        let marker = "must-not-be-in-platform-environment";
        let mut request = helper_request("platform-env", temp.path());
        request
            .env
            .insert(OsString::from("SystemRoot"), OsString::from(marker));
        request
            .env
            .insert(OsString::from("ComSpec"), OsString::from(marker));

        let output = SystemProcessPort::new()
            .run(request, CancellationToken::new())
            .await
            .expect("platform environment probe must run");

        assert_eq!(output.status, ProcessStatus::Exited(0));
        assert!(!output.stdout.text.contains(marker));
        let mut values = output
            .stdout
            .text
            .lines()
            .filter_map(|line| line.split_once('='));
        let system_root = PathBuf::from(values.next().unwrap().1);
        let comspec = PathBuf::from(values.next().unwrap().1);
        assert!(system_root.is_absolute() && system_root.is_dir());
        assert!(comspec.is_absolute() && comspec.is_file());
        assert_eq!(
            comspec
                .file_name()
                .unwrap()
                .to_string_lossy()
                .to_ascii_lowercase(),
            "cmd.exe"
        );
    }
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
