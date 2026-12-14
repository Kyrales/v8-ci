use super::{
    CapturedOutput, ProcessError, ProcessOutput, ProcessPort, ProcessRequest, ProcessStatus,
    ProcessStream,
};
use crate::stage_log::{ProcessStatus as LogProcessStatus, StreamKind, StreamingRedactor};
use async_trait::async_trait;
use process_wrap::tokio::{KillOnDrop, TokioChildWrapper, TokioCommandWrap};
use std::io::{self, ErrorKind};
use std::path::{Component, Path};
use std::process::{ExitStatus, Stdio};
use std::time::{Duration, Instant};
use tokio::io::{AsyncRead, AsyncReadExt};
use tokio::task::JoinHandle;
use tokio_util::sync::CancellationToken;

#[cfg(windows)]
use process_wrap::tokio::JobObject;
#[cfg(unix)]
use process_wrap::tokio::ProcessGroup;

#[cfg(unix)]
const TERMINATION_GRACE: Duration = Duration::from_millis(250);
const SHUTDOWN_LIMIT: Duration = Duration::from_secs(2);

#[derive(Clone, Copy, Debug, Default)]
pub struct SystemProcessPort;

impl SystemProcessPort {
    pub const OUTPUT_LIMIT: usize = 1024 * 1024;

    pub const fn new() -> Self {
        Self
    }
}

#[async_trait]
impl ProcessPort for SystemProcessPort {
    async fn run(
        &self,
        request: ProcessRequest,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        if cancellation.is_cancelled() {
            return Err(ProcessError::Cancelled);
        }
        validate_executable(&request.executable)?;
        let cwd = validate_cwd(&request.cwd)?;
        let started = Instant::now();
        let redactions = request
            .log
            .as_ref()
            .map(|log| log.redactions.merged(request.sensitivity.redactions()))
            .unwrap_or_else(|| request.sensitivity.redactions().clone());
        let timeout = request.timeout;
        let interruptible = timeout != Duration::MAX;
        if let Some(log) = &request.log {
            log.stage
                .process_started(&log.process_id, redactions.redact(&log.command), timeout)
                .await
                .map_err(stage_log_error)?;
        }

        let mut command = TokioCommandWrap::with_new(&request.executable, |command| {
            command
                .args(&request.args)
                .current_dir(cwd)
                .env_clear()
                .stdin(Stdio::null())
                .stdout(Stdio::piped())
                .stderr(Stdio::piped());
            command.envs(&request.env);
            add_platform_environment(command);
        });
        command.wrap(KillOnDrop);
        #[cfg(windows)]
        command.wrap(JobObject);
        #[cfg(unix)]
        command.wrap(ProcessGroup::leader());

        if cancellation.is_cancelled() {
            return Err(ProcessError::Cancelled);
        }
        let child = match command.spawn() {
            Ok(child) => child,
            Err(error) => {
                if let Some(log) = &request.log {
                    let _ = log
                        .stage
                        .message(
                            "ПРОЦЕСС",
                            format!("Не удалось запустить {}: {}", log.process_id, error.kind()),
                        )
                        .await;
                    let _ = log
                        .stage
                        .process_finished(
                            &log.process_id,
                            LogProcessStatus::Terminated,
                            started.elapsed(),
                        )
                        .await;
                }
                return Err(ProcessError::Spawn { kind: error.kind() });
            }
        };
        let mut owner = ProcessOwner::new(child);
        let stdout = owner.child_mut().stdout().take().ok_or(ProcessError::Io {
            stream: ProcessStream::Stdout,
            kind: ErrorKind::BrokenPipe,
        })?;
        let stderr = owner.child_mut().stderr().take().ok_or(ProcessError::Io {
            stream: ProcessStream::Stderr,
            kind: ErrorKind::BrokenPipe,
        })?;
        let log_failure = CancellationToken::new();
        let stdout_reader = tokio::spawn(read_stream(
            stdout,
            request.log.clone(),
            StreamKind::Stdout,
            redactions.clone(),
            log_failure.clone(),
        ));
        let stderr_reader = tokio::spawn(read_stream(
            stderr,
            request.log.clone(),
            StreamKind::Stderr,
            redactions.clone(),
            log_failure.clone(),
        ));

        enum Completion {
            Exited(io::Result<ExitStatus>),
            Cancelled,
            Timeout,
            LogFailed,
        }

        let completion = tokio::select! {
            biased;
            _ = cancellation.cancelled(), if interruptible => Completion::Cancelled,
            _ = tokio::time::sleep(timeout), if interruptible => Completion::Timeout,
            _ = log_failure.cancelled(), if interruptible => Completion::LogFailed,
            status = Box::into_pin(owner.child_mut().wait()) => Completion::Exited(status),
        };

        let result = match completion {
            Completion::Exited(status) => {
                let status = status.map_err(|error| ProcessError::Io {
                    stream: ProcessStream::Lifecycle,
                    kind: error.kind(),
                })?;
                owner.disarm();
                Ok(status_from(status))
            }
            Completion::Cancelled => {
                if let Some(log) = &request.log {
                    log.stage
                        .message(
                            "ПРОЦЕСС",
                            format!("Запрошена отмена {}; начинается остановка", log.process_id),
                        )
                        .await
                        .map_err(stage_log_error)?;
                }
                shutdown(&mut owner).await?;
                Err(ProcessError::Cancelled)
            }
            Completion::Timeout => {
                if cancellation.is_cancelled() {
                    if let Some(log) = &request.log {
                        log.stage
                            .message(
                                "ПРОЦЕСС",
                                format!(
                                    "Запрошена отмена {}; начинается остановка",
                                    log.process_id
                                ),
                            )
                            .await
                            .map_err(stage_log_error)?;
                    }
                    shutdown(&mut owner).await?;
                    Err(ProcessError::Cancelled)
                } else {
                    if let Some(log) = &request.log {
                        log.stage
                            .message(
                                "ПРОЦЕСС",
                                format!("Истёк таймаут {}; начинается остановка", log.process_id),
                            )
                            .await
                            .map_err(stage_log_error)?;
                    }
                    shutdown(&mut owner).await?;
                    Err(ProcessError::Timeout)
                }
            }
            Completion::LogFailed => {
                shutdown(&mut owner).await?;
                Err(ProcessError::Io {
                    stream: ProcessStream::Lifecycle,
                    kind: ErrorKind::BrokenPipe,
                })
            }
        };

        let stdout = collect_reader(stdout_reader, ProcessStream::Stdout).await;
        let stderr = collect_reader(stderr_reader, ProcessStream::Stderr).await;
        let stdout = stdout?;
        let stderr = stderr?;
        if let Some(log) = &request.log {
            let status = match &result {
                Ok(ProcessStatus::Exited(code)) => LogProcessStatus::Exited(*code),
                Ok(ProcessStatus::Signaled(_) | ProcessStatus::Unknown) => {
                    LogProcessStatus::Terminated
                }
                Err(ProcessError::Timeout) => LogProcessStatus::TimedOut,
                Err(ProcessError::Cancelled) => LogProcessStatus::Cancelled,
                Err(_) => LogProcessStatus::Terminated,
            };
            log.stage
                .process_finished(&log.process_id, status, started.elapsed())
                .await
                .map_err(stage_log_error)?;
        }
        let status = result?;
        Ok(ProcessOutput {
            status,
            stdout: CapturedOutput {
                text: redactions
                    .redact_output(&String::from_utf8_lossy(&stdout.bytes), stdout.truncated),
                truncated: stdout.truncated,
            },
            stderr: CapturedOutput {
                text: redactions
                    .redact_output(&String::from_utf8_lossy(&stderr.bytes), stderr.truncated),
                truncated: stderr.truncated,
            },
            duration: started.elapsed(),
        })
    }
}

fn validate_executable(executable: &Path) -> Result<(), ProcessError> {
    if !executable.is_absolute()
        || executable
            .components()
            .any(|component| matches!(component, Component::CurDir | Component::ParentDir))
    {
        return Err(ProcessError::InvalidExecutable);
    }
    Ok(())
}

fn validate_cwd(cwd: &Path) -> Result<std::path::PathBuf, ProcessError> {
    if !cwd.is_absolute() {
        return Err(ProcessError::InvalidWorkingDirectory);
    }
    let canonical = cwd
        .canonicalize()
        .map_err(|_| ProcessError::InvalidWorkingDirectory)?;
    if !canonical.is_dir() {
        return Err(ProcessError::InvalidWorkingDirectory);
    }
    Ok(canonical)
}

fn add_platform_environment(command: &mut tokio::process::Command) {
    // Unix starts empty. Windows derives loader/shell paths from kernel32 instead of
    // inheriting environment values, which may contain secrets or attacker input.
    #[cfg(windows)]
    {
        command.env_remove("SystemRoot").env_remove("ComSpec");
        if let Some(windows) = trusted_windows_directory() {
            command.env("SystemRoot", &windows);
            let comspec = windows.join("System32").join("cmd.exe");
            if comspec.is_file() {
                command.env("ComSpec", comspec);
            }
        }
    }
    #[cfg(unix)]
    let _ = command;
}

#[cfg(windows)]
fn trusted_windows_directory() -> Option<std::path::PathBuf> {
    use std::ffi::OsString;
    use std::os::windows::ffi::OsStringExt;
    use windows_sys::Win32::System::SystemInformation::GetWindowsDirectoryW;

    let mut buffer = vec![0_u16; 32_768];
    let length = unsafe { GetWindowsDirectoryW(buffer.as_mut_ptr(), buffer.len() as u32) } as usize;
    if length == 0 || length >= buffer.len() {
        return None;
    }
    let path = std::path::PathBuf::from(OsString::from_wide(&buffer[..length]));
    (path.is_absolute() && path.is_dir()).then_some(path)
}

struct ProcessOwner {
    child: Box<dyn TokioChildWrapper>,
    armed: bool,
}

impl ProcessOwner {
    fn new(child: Box<dyn TokioChildWrapper>) -> Self {
        Self { child, armed: true }
    }

    fn child_mut(&mut self) -> &mut dyn TokioChildWrapper {
        self.child.as_mut()
    }

    fn disarm(&mut self) {
        self.armed = false;
    }
}

impl Drop for ProcessOwner {
    fn drop(&mut self) {
        if self.armed {
            let _ = self.child.start_kill();
        }
    }
}

async fn shutdown(owner: &mut ProcessOwner) -> Result<(), ProcessError> {
    #[cfg(unix)]
    {
        owner.child.signal(libc::SIGTERM).map_err(shutdown_error)?;
        if let Ok(wait_result) =
            tokio::time::timeout(TERMINATION_GRACE, Box::into_pin(owner.child.wait())).await
        {
            wait_result.map_err(shutdown_error)?;
            owner.disarm();
            return Ok(());
        }
    }

    owner.child.start_kill().map_err(shutdown_error)?;
    tokio::time::timeout(SHUTDOWN_LIMIT, Box::into_pin(owner.child.wait()))
        .await
        .map_err(|_| shutdown_error(io::Error::new(ErrorKind::TimedOut, "shutdown timeout")))?
        .map_err(shutdown_error)?;
    owner.disarm();
    Ok(())
}

fn shutdown_error(error: io::Error) -> ProcessError {
    ProcessError::Shutdown { kind: error.kind() }
}

struct BoundedBytes {
    bytes: Vec<u8>,
    truncated: bool,
}

async fn read_stream(
    mut reader: impl AsyncRead + Unpin,
    log: Option<super::port::ProcessLogContext>,
    stream: StreamKind,
    redactions: crate::config::RedactionSet,
    log_failure: CancellationToken,
) -> io::Result<BoundedBytes> {
    let mut bytes = Vec::with_capacity(SystemProcessPort::OUTPUT_LIMIT);
    let mut truncated = false;
    let mut chunk = [0_u8; 8192];
    let mut stream_redactor = StreamingRedactor::new(redactions);
    loop {
        let count = reader.read(&mut chunk).await?;
        if count == 0 {
            break;
        }
        if let Some(log) = &log {
            let safe = stream_redactor.push(&chunk[..count]);
            if !safe.is_empty()
                && log
                    .stage
                    .output_redacted(&log.process_id, stream, safe.as_bytes())
                    .await
                    .is_err()
            {
                log_failure.cancel();
                return Err(io::Error::new(ErrorKind::BrokenPipe, "stage log closed"));
            }
        }
        let remaining = SystemProcessPort::OUTPUT_LIMIT.saturating_sub(bytes.len());
        let kept = count.min(remaining);
        bytes.extend_from_slice(&chunk[..kept]);
        truncated |= kept < count;
    }
    if let Some(log) = &log {
        let safe = stream_redactor.finish();
        if !safe.is_empty()
            && log
                .stage
                .output_redacted(&log.process_id, stream, safe.as_bytes())
                .await
                .is_err()
        {
            log_failure.cancel();
            return Err(io::Error::new(ErrorKind::BrokenPipe, "stage log closed"));
        }
    }
    Ok(BoundedBytes { bytes, truncated })
}

fn stage_log_error(_: crate::stage_log::StageLogError) -> ProcessError {
    ProcessError::Io {
        stream: ProcessStream::Lifecycle,
        kind: ErrorKind::BrokenPipe,
    }
}

async fn collect_reader(
    reader: JoinHandle<io::Result<BoundedBytes>>,
    stream: ProcessStream,
) -> Result<BoundedBytes, ProcessError> {
    reader
        .await
        .map_err(|_| ProcessError::Io {
            stream,
            kind: ErrorKind::Other,
        })?
        .map_err(|error| ProcessError::Io {
            stream,
            kind: error.kind(),
        })
}

#[cfg(windows)]
fn status_from(status: ExitStatus) -> ProcessStatus {
    status
        .code()
        .map(ProcessStatus::Exited)
        .unwrap_or(ProcessStatus::Unknown)
}

#[cfg(unix)]
fn status_from(status: ExitStatus) -> ProcessStatus {
    use std::os::unix::process::ExitStatusExt;
    if let Some(code) = status.code() {
        ProcessStatus::Exited(code)
    } else if let Some(signal) = status.signal() {
        ProcessStatus::Signaled(signal)
    } else {
        ProcessStatus::Unknown
    }
}
