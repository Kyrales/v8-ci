use super::{
    CapturedOutput, ProcessError, ProcessOutput, ProcessPort, ProcessRequest, ProcessStatus,
    ProcessStream,
};
use async_trait::async_trait;
use process_wrap::tokio::{KillOnDrop, TokioChildWrapper, TokioCommandWrap};
use std::io::{self, ErrorKind, Write};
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
pub struct SystemProcessPort {
    live_output: bool,
}

impl SystemProcessPort {
    pub const OUTPUT_LIMIT: usize = 1024 * 1024;

    pub const fn new() -> Self {
        Self { live_output: false }
    }

    pub const fn live() -> Self {
        Self { live_output: true }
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
        let redactions = request.sensitivity.redactions().clone();
        let stream_live = self.live_output
            && !request.sensitivity.is_sensitive()
            && redactions.supports_line_streaming();
        let timeout = request.timeout;
        let process_label = request
            .executable
            .file_name()
            .and_then(|name| name.to_str())
            .unwrap_or("process")
            .to_owned();

        let mut command = TokioCommandWrap::with_new(&request.executable, |command| {
            command
                .args(&request.args)
                .current_dir(cwd)
                .env_clear()
                .stdin(Stdio::null())
                .stdout(Stdio::piped())
                .stderr(Stdio::piped());
            add_platform_environment(command);
            command.envs(&request.env);
        });
        command.wrap(KillOnDrop);
        #[cfg(windows)]
        command.wrap(JobObject);
        #[cfg(unix)]
        command.wrap(ProcessGroup::leader());

        let child = command
            .spawn()
            .map_err(|error| ProcessError::Spawn { kind: error.kind() })?;
        if stream_live {
            eprintln!("[v8-ci] process started: {process_label}");
        }
        let mut owner = ProcessOwner::new(child);
        let stdout = owner.child_mut().stdout().take().ok_or(ProcessError::Io {
            stream: ProcessStream::Stdout,
            kind: ErrorKind::BrokenPipe,
        })?;
        let stderr = owner.child_mut().stderr().take().ok_or(ProcessError::Io {
            stream: ProcessStream::Stderr,
            kind: ErrorKind::BrokenPipe,
        })?;
        let stdout_reader = tokio::spawn(read_bounded(
            stdout,
            stream_live.then(|| LiveOutput::new(redactions.clone())),
        ));
        let stderr_reader = tokio::spawn(read_bounded(
            stderr,
            stream_live.then(|| LiveOutput::new(redactions.clone())),
        ));

        enum Completion {
            Exited(io::Result<ExitStatus>),
            Cancelled,
            Timeout,
        }

        let completion = tokio::select! {
            biased;
            _ = cancellation.cancelled() => Completion::Cancelled,
            _ = tokio::time::sleep(timeout) => Completion::Timeout,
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
                shutdown(&mut owner).await?;
                Err(ProcessError::Cancelled)
            }
            Completion::Timeout => {
                if cancellation.is_cancelled() {
                    shutdown(&mut owner).await?;
                    Err(ProcessError::Cancelled)
                } else {
                    shutdown(&mut owner).await?;
                    Err(ProcessError::Timeout)
                }
            }
        };

        let stdout = collect_reader(stdout_reader, ProcessStream::Stdout).await;
        let stderr = collect_reader(stderr_reader, ProcessStream::Stderr).await;
        let status = result?;
        let stdout = stdout?;
        let stderr = stderr?;
        if stream_live {
            eprintln!("[v8-ci] process finished: {process_label}");
        }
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
    // Unix starts empty. Windows keeps only SystemRoot, which the Win32 loader and
    // side-by-side assembly resolution may require. No shell variables are inherited.
    #[cfg(windows)]
    if let Some(system_root) = std::env::var_os("SystemRoot") {
        command.env("SystemRoot", system_root);
    }
    #[cfg(unix)]
    let _ = command;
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

struct LiveOutput {
    redactions: crate::config::RedactionSet,
    pending: Vec<u8>,
}

impl LiveOutput {
    fn new(redactions: crate::config::RedactionSet) -> Self {
        Self {
            redactions,
            pending: Vec::new(),
        }
    }

    fn accept(&mut self, bytes: &[u8]) {
        self.pending.extend_from_slice(bytes);
        while let Some(end) = self.pending.iter().position(|byte| *byte == b'\n') {
            let line = self.pending.drain(..=end).collect::<Vec<_>>();
            self.write(&line);
        }
    }

    fn finish(mut self) {
        if !self.pending.is_empty() {
            let pending = std::mem::take(&mut self.pending);
            self.write(&pending);
        }
    }

    fn write(&self, bytes: &[u8]) {
        let text = self.redactions.redact(&String::from_utf8_lossy(bytes));
        let mut output = io::stderr().lock();
        let result = output
            .write_all(text.as_bytes())
            .and_then(|_| output.flush());
        let _ = result;
    }
}

async fn read_bounded(
    mut reader: impl AsyncRead + Unpin,
    mut live: Option<LiveOutput>,
) -> io::Result<BoundedBytes> {
    let mut bytes = Vec::with_capacity(SystemProcessPort::OUTPUT_LIMIT);
    let mut truncated = false;
    let mut chunk = [0_u8; 8192];
    loop {
        let count = reader.read(&mut chunk).await?;
        if count == 0 {
            break;
        }
        if let Some(live) = &mut live {
            live.accept(&chunk[..count]);
        }
        let remaining = SystemProcessPort::OUTPUT_LIMIT.saturating_sub(bytes.len());
        let kept = count.min(remaining);
        bytes.extend_from_slice(&chunk[..kept]);
        truncated |= kept < count;
    }
    if let Some(live) = live {
        live.finish();
    }
    Ok(BoundedBytes { bytes, truncated })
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
